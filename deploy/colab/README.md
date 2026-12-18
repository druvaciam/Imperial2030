# Imperial 2030 RL Training on Google Colab

Runs the self-contained Linux `x86_64` `Imperial2030.Server --training` engine and `python_rl/train.py` inside a single Colab GPU VM, saving checkpoints and ONNX exports to Google Drive (and optionally AWS S3).

## Quick Start

1. **Upload the notebook:** Open [colab.research.google.com](https://colab.research.google.com/) → **File → Upload notebook** → select `deploy/colab/train_colab.ipynb`.
2. **Select runtime:** **Runtime → Change runtime type**:
   - **Best value:** `T4 GPU` + **High-RAM** (`8 vCPU`, `51 GB RAM`, ~1.7–2.0 CU/hr)
   - **Fastest (best for `RL-9` GNN):** `L4 GPU` (`12 vCPU`, `53 GB RAM`, ~3.0–4.8 CU/hr)
   - Avoid `A100` (same 12 vCPUs as `L4` at ~3× the CU burn rate).
3. **Provide the Linux training bundle (`latest-linux-x64.tar.gz`)** via either option:
   - **Option A — Google Drive (no AWS credentials in Colab):**
     Download the bundle you already published to S3:
     ```powershell
     aws s3 cp s3://imperial2030-rl-training-267950237925/bundles/latest-linux-x64.tar.gz . --region eu-central-1
     ```
     Upload `latest-linux-x64.tar.gz` to `MyDrive/Imperial2030_RL/latest-linux-x64.tar.gz` (and optionally copy any existing local `python_rl/RL-9*` checkpoints into `MyDrive/Imperial2030_RL/checkpoints/RL-9/` to resume from where your PC left off).
   - **Option B — Pull directly from AWS S3:**
     In Colab's left sidebar (**Secrets / key icon**), add `AWS_ACCESS_KEY_ID` and `AWS_SECRET_ACCESS_KEY`, toggle notebook access on, and set `BUNDLE_SOURCE = "s3"` in Cell 1.
4. **Run Cells 1 → 6** in order. Checkpoints sync atomically to `MyDrive/Imperial2030_RL/checkpoints/<BOT_TYPE>/` every 5 minutes and on interrupt/completion.
5. **Disconnect when done:** Run Cell 8 and **Runtime → Disconnect and delete runtime** so idle GPU time does not keep burning Compute Units.
