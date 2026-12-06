# RL-6: fix the training reward, add the missing moves and inputs, self-play

> Replaces the previous plan in this file ("Extract the game engine from the controllers"), which is
> implemented: every phase is done and `Server/Engine/` holds the engines. Its text is in git history.

Status: **done (approved without self-play).** Also fixed on the way: episodes now start at the agent's
first decision (the reset used to hand Python an opponent's turn with an all-false mask), and the
trainee's answer is only read by the trainee's strategy (an older RL opponent asked a battle question
ahead of it used to answer with the trainee's action).

Goal: train RL-6 from scratch on a corrected objective, with every decision the rules give a player.
RL-5 and older `.onnx` models keep playing at full strength (rule #17). RL-5 can no longer *train* on
the new server, because the state and action sizes change.

## 1. Reward fixes (`TcpTrainingServer`, `train.py`)

| # | Change | Why |
|---|---|---|
| 1.1 | The dense score estimate becomes potential-based shaping: `gamma * Phi(next) - Phi(now)`, with `Phi = 0` on the final step. `gamma` comes from `train.py` in the reset request. | Today the estimate's final value stays in the return, so the agent is paid for ending the game holding bonds the estimate overrates (90% floor on a bond's price). Potential-based shaping cannot change which play is best; only the real result decides it. The estimate itself (`CalculateVP`) is left as it is, so it keeps guiding learning early. |
| 1.2 | Remove the investor shaping (`-50 x weight` for passing, `+20 x weight` for buying). | It pays for buying anything in a nation above power 5, whatever the bond is worth. The personal-contribution and missed-interest penalties stay; they track real money lost. |
| 1.3 | `SHAPING_SCALE_FINAL` 0.30 → 0.0. | Hand-made rewards fade out completely by the end of the curriculum (10M steps). |
| 1.4 | The win/loss bonus uses `Game.GetRankedPlayers()` (rulebook p.6 tie-break). | A tied score now gets the bonus or penalty the rules give it, instead of nothing. |
| 1.5 | `VecNormalize(gamma=0.995)`, matching PPO. | It defaulted to 0.99. |

## 2. New moves (actions appended after 204; rule #17)

Every new move goes into the shared bot contract (`IBotStrategy`) first (rule #34). The base behavior
is exactly what bots do today, so heuristic opponents play the same.

| # | Move | Actions | Rulebook | How |
|---|---|---|---|---|
| 2.1 | First placement on any space | 205 = Taxation, 206 = Maneuver 2 | p.6 "placed on any space" | Valid only when the nation has no rondel position. Actions 0–5 still mean spaces 1–6. |
| 2.2 | Hostile or friendly | 207 = hostile, 208 = friendly | p.10 "has to decide whether the army is hostile or friendly"; battles: "may destroy" | A second question after a destination (or "stay") when there is a choice: a foreign home province, or a region with foreign units. Not asked when p.10 forces friendly (last unoccupied factory). New `IBotStrategy.DecideHostility(game, unit, target, controller, hasEnemy, isForeignHome)`, base = today's `DetermineHostility`. |
| 2.3 | Swiss Bank forces a stop | 209 = force, 210 = let pass | p.12 "may force nations ... not to pass over Investor" | New `IBotStrategy.ShouldForceSwissBankStop(game, responder, nation)`, base = today's rule in `BotService` (force if it holds a bond of that nation). The training loop stops for the agent when it is asked. |
| 2.4 | Bond trade-in | 211 = no trade-in, 212–219 = return my bond of cost 2/4/6/9/12/16/20/25 | p.11 "increase one existing bond of the same nation ... pay only the difference" | Buying is two questions: which bond (9–62, unchanged), then which bond to return, only if a trade-in is possible. The buy mask also allows a bond reachable only through a trade-in. New `IBotStrategy.ChooseTradeIn(game, actor, bond, candidates)`, base = none (heuristics filter by cash, so they are unchanged). `BotService` passes the choice to `InvestorEngine.Buy`, which already supports it. |

Old models: each decision method checks the model's real output width against **that decision's own
action range**, not `TotalActionSize`. Otherwise raising `TotalActionSize` would quietly switch
RL-5's factory and import decisions to the heuristic fallback. Old models never see the new questions.
They get today's behavior: always hostile, the bond rule for the Swiss Bank, no trade-in, placement on
spaces 1–6.

## 3. New inputs (floats appended after 3171; rule #17)

| # | Input | Size |
|---|---|---|
| 3.1 | Pending battle, done right: flag, attacker, the defender being asked, **battle location** | 1 + 6 + 6 + 62 |
| 3.2 | Which kind of decision this is (rondel, first placement, bond, trade-in, battle, move, hostility, factory build, factory destroy, import, Swiss Bank) | 11 |
| 3.3 | The question's subject: the move's destination (hostility), the chosen bond (trade-in), the nation (Swiss Bank) | 63 + 54 + 6 |
| 3.4 | Where the acting nation still has unmoved units | 62 |
| 3.5 | Seat order of each scoreboard row, counted clockwise from the agent, plus the number of players | 6 + 1 |

3.1 also fixes a bug I found in the existing battle input: it tests `defender != default`, and
`default(Nation)` is Russia, so a Russian defender reads as "no battle". The old floats are left as
they are, because RL-5 learned on them.

## 4. Player counts (`train.py`, `imperial_env.py`, `TcpTrainingServer`)

No self-play (user decision): opponents stay RL…RL-5 plus the heuristic bots, on the existing
opponent curriculum.

- 4.1 Player count per game sampled from {3, 4, 5, 6}, weights 1/1/2/4 (6 stays most common, since
  live games and evaluation use it). The server builds N players. The state already pads to 6.
  Evaluation stays at 6 players against RL…RL-5 + Default, so results stay comparable.

## 5. Speed (`RLBotStrategy`, `TcpTrainingServer`)

- 5.1 One state encoder. The training server calls `RLBotStrategy`'s instead of keeping its own
  ~300-line copy. They are identical today, and every new input would otherwise be written twice.
- 5.2 Build per-call lookups once (units by territory and nation, territory states by id) instead of
  rescanning every unit for every region.
- 5.3 Guard: before the refactor, record the state vector for a few hundred positions from seeded games
  into a test fixture. The new encoder must reproduce floats 0–3171 exactly. Measure steps/second
  before and after.

## 6. Network (`train.py`, `export_onnx.py`; fresh runs only)

- 6.1 `--arch resmlp` (opt-in; the default stays `mlp`, the network RL-2..RL-5 use, so RL-6 changes one
  thing less - user decision): separate actor and critic, each
  Linear(→1024) + 2 residual blocks (LayerNorm, Linear, ReLU, Linear). The ONNX export keeps one input
  and one output, so the C# side does not change. `--arch mlp` keeps today's [1024, 1024].
- 6.2 Learning-rate schedule unchanged. It is the one measured as stable (see the train.py comment).
  Changing it would be a guess, and the constants also drive RL-5's resume.

Not in this plan: look-ahead search with the critic (it needs the critic trained on the clean
objective from section 1 first).

## Verification

1. Test first for every behavior change (C# xUnit; Python unittest), watching each fail before the fix.
2. Golden-fixture test (5.3) for old-model input parity; old-model decisions still use ONNX (action
   counters non-zero, `InvalidActionCount` 0); `TestRLBotWinRate` back at baseline for RL-5.
3. Full `dotnet test` and all Python tests.
4. Training smoke on my own port (15296): RL-6 fresh, `--n-envs 4`, ~20k steps across player counts,
   No crash, every new action taken at least once.
5. Docs: `rlbot.info.txt`, `CLAUDE.md`, `imperial_env.py` sizes and action comment.
