import gymnasium as gym
import numpy as np
from gymnasium import spaces
import socket
import json
from opponent_curriculum import choose_episode_opponents

# Must match RLBotStrategy.StateSize / TotalActionSize in the C# server.
#
# Gymnasium needs the spaces declared in __init__, before the socket has told us anything, so these
# cannot simply be read from the server. They are therefore a *fallback*: the server reports its real
# sizes in the reset response (ResetResponse.stateSize / actionSize) and _check_shapes below fails
# loudly on any mismatch. Rule #17 in .agents/AGENTS.md encourages appending to the state vector, which
# is exactly the change that would otherwise leave these silently stale — the env would keep declaring
# the old width while the server sent the new one, and training would run on misaligned feature indices
# and produce a worthless model with no error anywhere.
DEFAULT_STATE_SIZE = 3450
DEFAULT_ACTION_SIZE = 220

# PPO's discount. The server pays the score estimate as potential-based shaping, gamma * Phi(next) -
# Phi(now), which is only neutral when it uses the same gamma the returns are computed with.
DEFAULT_GAMMA = 0.995

# Players per game, agent included, with relative weights - sampled per episode. Live games and the
# evaluation suite are six-player, so six stays the most common.
DEFAULT_PLAYER_COUNT_WEIGHTS = {3: 1, 4: 1, 5: 2, 6: 4}
SIX_PLAYERS = {6: 1}


# The C# training server's default. It reads Training:Port, so a second server (a smoke run beside a
# real training run) can listen elsewhere - pass the same port here.
DEFAULT_TRAINING_PORT = 5295


def sample_player_count(rng, weights):
    """One player count from {count: weight}; the C# server accepts 2-6."""
    counts = sorted(weights)
    if not counts or any(c < 2 or c > 6 for c in counts) or any(weights[c] < 0 for c in counts):
        raise ValueError(f"player counts must be 2-6 with non-negative weights, got {weights}")
    p = np.array([weights[c] for c in counts], dtype=np.float64)
    if p.sum() <= 0:
        raise ValueError(f"player count weights sum to zero: {weights}")
    return int(rng.choice(counts, p=p / p.sum()))


class ImperialEnv(gym.Env):
    """Custom Environment that follows gym interface"""
    metadata = {'render.modes': ['human']}

    def __init__(self, host="127.0.0.1", port=DEFAULT_TRAINING_PORT, bot_type="RL", opponents=None,
                 gamma=DEFAULT_GAMMA, player_count_weights=None,
                 heuristic_opponents=None, heuristic_table_prob=0.0):
        super(ImperialEnv, self).__init__()
        self.host = host
        self.port = port
        self.bot_type = bot_type
        self.opponents = list(opponents) if opponents is not None else []
        self.heuristic_opponents = list(heuristic_opponents) if heuristic_opponents is not None else []
        prob = float(heuristic_table_prob)
        if prob < 0.0 or prob > 1.0:
            raise ValueError(f"heuristic_table_prob must be in [0.0, 1.0], got {heuristic_table_prob}")
        self.heuristic_table_prob = prob
        self.session_id = None
        self.gamma = float(gamma)
        self.player_count_weights = dict(player_count_weights or SIX_PLAYERS)
        self.last_player_count = None
        self.last_opponents = None

        # Curriculum scales pushed in by the trainer via VecEnv.env_method("set_curriculum", ...) and sent
        # to the C# server on every reset. 1.0/1.0 is the historical reward function exactly, so an env
        # nobody ever calls set_curriculum on behaves as it always did.
        self.shaping_scale = 1.0
        self.factory_penalty_scale = 1.0

        self._connect_socket()

        # Actions: 0-6=Rondel, 7=Fight, 8=Retreat, 9-62=BuyBond, 63=Pass, 64-125=Maneuver Select, 126=Maneuver DoNotMove,
        # 127-188=Maneuver Move, 189=DestroyFactory, 190=KeepFactory, 191=StopImport,
        # 192-199=ImportPlace (4 home slots x [Army, Fleet], slot order = nation's home territories sorted by Id),
        # 200=SkipFactoryBuild, 201-204=BuildFactory (4 home slots, same slot order).
        # RL-6 onward: 205/206=first placement on Taxation/Maneuver 2, 207=Hostile, 208=Friendly,
        # 209=Swiss Bank forces the stop, 210=lets it pass, 211=no trade-in, 212-219=trade in the bond
        # costing 2/4/6/9/12/16/20/25.
        self.action_space = spaces.Discrete(DEFAULT_ACTION_SIZE)

        # State: per-nation totalInterestOwed x6, plus acting-nation investor payment preview x2, etc.
        self.observation_space = spaces.Box(
            low=-np.inf, high=np.inf, shape=(DEFAULT_STATE_SIZE,), dtype=np.float32)

    def _connect_socket(self):
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self.sock.connect((self.host, self.port))
        self.sock_file = self.sock.makefile('rw', encoding='utf-8')

    def _request(self, data):
        """One request/response round trip. Raises ConnectionError if the socket is gone."""
        self.sock_file.write(json.dumps(data) + '\n')
        self.sock_file.flush()
        line = self.sock_file.readline()
        if not line:
            raise ConnectionError("Training server closed the connection")
        return json.loads(line)

    def _send_receive(self, data):
        try:
            return self._request(data)
        except (ConnectionError, BrokenPipeError, OSError) as first_error:
            # Only a `reset` may be retried. The server drops a session when its connection dies
            # (TcpTrainingServer: `_sessions.TryRemove(currentSessionId, ...)`), so replaying a `step`
            # on a fresh socket sends a sessionId the server has already discarded — it cannot succeed,
            # and the old code's blind retry turned that into a confusing JSONDecodeError instead of a
            # clear "your episode is gone".
            if data.get("command") != "reset":
                raise ConnectionError(
                    f"Lost connection to the training server mid-episode ({first_error}). The session "
                    f"was discarded server-side; the episode cannot be resumed. Call reset()."
                ) from first_error

            try:
                self.sock.close()
            except OSError:
                pass
            self._connect_socket()
            return self._request(data)

    def _check_shapes(self, res, obs):
        """
        Fails loudly when the server's vector no longer matches what this env declares.

        Deliberately an exception rather than a warning: a size mismatch does not degrade training, it
        invalidates it, and a warning in a long training run scrolls past unread.
        """
        server_state = res.get("stateSize")
        if server_state is not None and server_state != DEFAULT_STATE_SIZE:
            raise ValueError(
                f"Server state vector is {server_state} floats, this env declares {DEFAULT_STATE_SIZE}. "
                f"RLBotStrategy.StateSize changed - update DEFAULT_STATE_SIZE in imperial_env.py "
                f"(see .agents/AGENTS.md rule #17) and retrain; existing .onnx models are unaffected."
            )

        server_actions = res.get("actionSize")
        if server_actions is not None and server_actions != DEFAULT_ACTION_SIZE:
            raise ValueError(
                f"Server action space is {server_actions}, this env declares {DEFAULT_ACTION_SIZE}. "
                f"RLBotStrategy.TotalActionSize changed - update DEFAULT_ACTION_SIZE in imperial_env.py."
            )

        # Also check what actually arrived, which covers servers predating the size fields above.
        if obs.shape[0] != DEFAULT_STATE_SIZE:
            raise ValueError(
                f"Server sent {obs.shape[0]} floats, this env declares {DEFAULT_STATE_SIZE}. "
                f"See .agents/AGENTS.md rule #17."
            )

    def step(self, action):
        if self.session_id is None:
            raise Exception("Call reset() before step()")

        res = self._send_receive({"command": "step", "sessionId": self.session_id, "action": int(action)})

        obs = np.array(res.get("state", []), dtype=np.float32)
        reward = float(res.get("reward", 0.0))
        done = bool(res.get("done", False))

        # A terminal step returns no further observation to validate against.
        if not done:
            self._check_shapes(res, obs)

        self.current_action_mask = np.array(res.get("actionMask", []), dtype=np.bool_)
        info = {"action_mask": self.current_action_mask}
        if done and "finalMargin" in res:
            # The real result, unshaped: what checkpoint selection judges a model by (checkpoint_selection.py).
            info["final_margin"] = float(res["finalMargin"])
            info["won"] = bool(res.get("won", False))
        if done and res.get("gameExport"):
            # Only when reset was asked to record the game: the whole game, importable into the game.
            info["game_export"] = res["gameExport"]
        return obs, reward, done, False, info

    def set_curriculum(self, shaping_scale, factory_penalty_scale, opponents=None,
                       heuristic_opponents=None, heuristic_table_prob=None):
        """Called through VecEnv.env_method, so it must work across SubprocVecEnv process boundaries -
        hence plain values and no shared state. Takes effect on the NEXT reset, which is the right
        granularity: changing the reward function or opponents underneath a half-played episode would
        make that episode incomparable to both the ones before and after it."""
        self.shaping_scale = float(shaping_scale)
        self.factory_penalty_scale = float(factory_penalty_scale)
        if opponents is not None:
            self.opponents = list(opponents)
        if heuristic_opponents is not None:
            self.heuristic_opponents = list(heuristic_opponents)
        if heuristic_table_prob is not None:
            prob = float(heuristic_table_prob)
            if prob < 0.0 or prob > 1.0:
                raise ValueError(f"heuristic_table_prob must be in [0.0, 1.0], got {heuristic_table_prob}")
            self.heuristic_table_prob = prob

    def reset(self, seed=None, options=None):
        super().reset(seed=seed)
        self.last_player_count = sample_player_count(self.np_random, self.player_count_weights)
        self.last_opponents = choose_episode_opponents(
            self.np_random,
            self.opponents,
            self.heuristic_opponents,
            self.heuristic_table_prob,
        )
        request = {
            "command": "reset",
            "botType": self.bot_type,
            "opponents": self.last_opponents,
            "shapingScale": self.shaping_scale,
            "factoryPenaltyScale": self.factory_penalty_scale,
            "gamma": self.gamma,
            "playerCount": self.last_player_count,
        }
        # options={"record_game": True}: the step that ends this game returns it (info["game_export"]).
        if options and options.get("record_game"):
            request["recordGame"] = True
        res = self._send_receive(request)
        self.session_id = res.get("sessionId")
        obs = np.array(res.get("state", []), dtype=np.float32)
        self._check_shapes(res, obs)

        self.current_action_mask = np.array(res.get("actionMask", []), dtype=np.bool_)
        info = {"action_mask": self.current_action_mask}
        return obs, info

    def action_masks(self):
        return self.current_action_mask
