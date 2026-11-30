"""One-time build step: turn the XTTS-v2 checkpoint into the files the listener's C# voice (src\\XttsVoice.cs) runs.

    tts-trial\\.venv-xtts\\Scripts\\python.exe -I tts\\export_xtts_onnx.py [--out models\\xtts] [--check] [--skip-export]

Writes, into --out:
  gpt.onnx         one decoding step of the 30-layer GPT, fp32 (the CPU fallback): embeddings + the cache so far
                   (past) in; normed hidden states (the "latents"), next-code logits and the grown cache (present) out.
  gpt.fp16.onnx    the same in fp16 for the GPU (DirectML); its cache is fp16 and stays on the GPU between steps.
  hifigan.onnx     GPT latents [1,T,1024] + speaker embedding [1,512,1] -> 24 kHz waveform.
  text_emb.bin, text_pos.bin, mel_emb.bin, mel_pos.bin   float32 embedding tables (C# adds them up itself).
  vocab.json       the BPE tokenizer, as shipped with the model.
  xtts.json        the shapes and special tokens the C# side needs.
  speakers\\*.bin  every built-in voice, and any voice saved by tts-trial\\say.ps1: gpt_cond_latent (32x1024) then
                   speaker_embedding (512), float32.
  tokens.json      (--check) reference tokenizations, for checking the C# tokenizer.

--check also compares the graphs against PyTorch and speaks test lines with a Python copy of the C# loop. Python is
needed for this step only (needs onnx, onnxconverter-common and, for --check, onnxruntime-directml in the venv); the
listener itself runs without it. The weights are under the Coqui Public Model License (non-commercial), accepted by
the user for this personal voice feature.
"""
import argparse, json, math, os, shutil, sys, time
from pathlib import Path

os.environ.setdefault("COQUI_TOS_AGREED", "1")
sys.stdout.reconfigure(encoding="utf-8")
here = Path(__file__).resolve().parent
p = argparse.ArgumentParser()
p.add_argument("--out", default=str(here.parent / "models" / "xtts"))
p.add_argument("--voices", default=str(here.parent / "tts-trial" / "voices"), help="say.ps1's saved voices (<name>.xtts.pt)")
p.add_argument("--check", action="store_true")
p.add_argument("--skip-export", action="store_true", help="only run --check against files already exported")
args = p.parse_args()

import numpy as np
import torch
import torch.nn.functional as F
from TTS.utils.manage import ModelManager
from TTS.tts.configs.xtts_config import XttsConfig
from TTS.tts.models.xtts import Xtts

out = Path(args.out)
out.mkdir(parents=True, exist_ok=True)
model_dir = str(ModelManager().download_model("tts_models/multilingual/multi-dataset/xtts_v2")[0])
if os.path.isfile(model_dir):   # coqui-tts 0.28 returns the checkpoint file, not its folder
    model_dir = os.path.dirname(model_dir)
config = XttsConfig()
config.load_json(os.path.join(model_dir, "config.json"))
model = Xtts.init_from_config(config)
model.load_checkpoint(config, checkpoint_dir=model_dir, use_deepspeed=False)
model.eval()
gpt = model.gpt
L, H, D = len(gpt.gpt.h), gpt.heads, gpt.model_dim // gpt.heads
print(f"XTTS-v2: {L} layers, {H} heads, dim {gpt.model_dim}", flush=True)


class Step(torch.nn.Module):
    """GPT-2 written out by hand from XTTS's weights: plain tensors in and out, so it exports cleanly."""

    def __init__(self):
        super().__init__()
        self.g = gpt.gpt
        self.final_norm = gpt.final_norm
        self.head = gpt.mel_head

    def forward(self, embeds, cache, past_len):
        # embeds [1,S,C]; cache [L,2,H,M,D] with rows [0, past_len) filled; past_len [1] int64
        # -> hidden [1,S,C] (normed), logits [1,V] (last position), cache_out: the cache with these S rows written in.
        # Every shape but S is fixed, so DirectML compiles the step once instead of once per code.
        S, M = embeds.shape[1], cache.shape[3]
        x = embeds[0]
        cols = torch.arange(M, device=x.device).unsqueeze(0)            # [1,M]
        rows = torch.arange(S, device=x.device).unsqueeze(1)            # [S,1]
        # each query sees the filled rows and the new ones up to its own; -1e4 survives fp16; a float Where, since
        # a Cast here trips the fp16 converter
        bias = torch.where(cols > rows + past_len, torch.full((), -1e4, dtype=x.dtype), torch.zeros((), dtype=x.dtype))
        at = (past_len + torch.arange(S, device=x.device)).view(1, 1, S, 1).expand(2, H, S, D)
        written = []
        for i, blk in enumerate(self.g.h):
            h = blk.ln_1(x)
            qkv = h @ blk.attn.c_attn.weight + blk.attn.c_attn.bias     # Conv1D: [S, 3C]
            q, k, v = qkv.split(gpt.model_dim, dim=1)
            q = q.view(S, H, D).transpose(0, 1)                         # [H,S,D]
            new = torch.stack([k.view(S, H, D).transpose(0, 1), v.view(S, H, D).transpose(0, 1)])  # [2,H,S,D]
            kv = torch.scatter(cache[i], 2, at, new)                    # [2,H,M,D]
            written.append(kv)
            att = (q @ kv[0].transpose(1, 2)) / math.sqrt(D) + bias     # [H,S,M]
            a = (torch.softmax(att, dim=-1) @ kv[1]).transpose(0, 1).reshape(S, gpt.model_dim)
            x = x + (a @ blk.attn.c_proj.weight + blk.attn.c_proj.bias)
            h = blk.ln_2(x)
            h = F.gelu(h @ blk.mlp.c_fc.weight + blk.mlp.c_fc.bias, approximate="tanh")
            x = x + (h @ blk.mlp.c_proj.weight + blk.mlp.c_proj.bias)
        hidden = self.final_norm(self.g.ln_f(x))                        # what XTTS calls the GPT latents
        logits = self.head(hidden[-1:])                                 # next code, from the last position
        return hidden.unsqueeze(0), logits, torch.stack(written)


class Vocoder(torch.nn.Module):
    def __init__(self):
        super().__init__()
        self.d = model.hifigan_decoder

    def forward(self, latents, speaker):
        d = self.d
        z = F.interpolate(latents.transpose(1, 2), scale_factor=[d.ar_mel_length_compression / d.output_hop_length], mode="linear")
        z = F.interpolate(z, scale_factor=[d.output_sample_rate / d.input_sample_rate], mode="linear")
        return d.waveform_decoder(z, g=speaker).squeeze(1)              # [1, N]


def save_table(name, t):
    a = t.detach().float().cpu().numpy().astype("<f4")
    a.tofile(out / name)
    return list(a.shape)


def save_voice(path, latent, embedding):
    np.concatenate([latent.float().cpu().numpy().ravel(), embedding.float().cpu().numpy().ravel()]).astype("<f4").tofile(path)


step, voc = Step().eval(), Vocoder().eval()
speakers = model.speaker_manager.speakers
maja = speakers["Maja Ruoho"]
latent0, spk0 = maja["gpt_cond_latent"].float(), maja["speaker_embedding"].float()

if not args.skip_export:
    started = time.perf_counter()
    meta = {
        "layers": L, "heads": H, "head_dim": D, "dim": gpt.model_dim,
        "start_text": gpt.start_text_token, "stop_text": gpt.stop_text_token,
        "start_audio": gpt.start_audio_token, "stop_audio": gpt.stop_audio_token,
        "audio_vocab": gpt.mel_head.out_features, "max_gen": gpt.max_gen_mel_tokens,
        "max_text_tokens": 400,
        # the cache's fixed length: the longest prefix (32 voice latents + 402 text + start code) plus max_gen codes
        "cache_len": 32 + gpt.max_text_tokens + 1 + gpt.max_gen_mel_tokens + 1, "sample_rate": model.hifigan_decoder.output_sample_rate,
        "tables": {
            "text_emb": save_table("text_emb.bin", gpt.text_embedding.weight),
            "text_pos": save_table("text_pos.bin", gpt.text_pos_embedding.emb.weight),
            "mel_emb": save_table("mel_emb.bin", gpt.mel_embedding.weight),
            "mel_pos": save_table("mel_pos.bin", gpt.mel_pos_embedding.emb.weight),
        },
        # XTTS's own inference() defaults, which the listener keeps (temperature comes from listener.json).
        "top_k": 50, "top_p": 0.85, "repetition_penalty": 10.0,
    }
    (out / "xtts.json").write_text(json.dumps(meta, indent=1), encoding="utf-8")
    shutil.copyfile(os.path.join(model_dir, "vocab.json"), out / "vocab.json")
    sp = out / "speakers"
    sp.mkdir(exist_ok=True)
    for name, s in speakers.items():
        save_voice(sp / f"{name}.bin", s["gpt_cond_latent"], s["speaker_embedding"])
    saved = sorted(Path(args.voices).glob("*.xtts.pt")) if Path(args.voices).exists() else []
    for f in saved:
        latent, embedding = torch.load(f)[:2]
        save_voice(sp / f"{f.name[:-len('.xtts.pt')]}.bin", latent, embedding)
    print(f"tables, vocab, {len(speakers)} built-in and {len(saved)} saved voices written", flush=True)

    with torch.no_grad():
        torch.onnx.export(
            step, (torch.randn(1, 40, gpt.model_dim), torch.zeros(L, 2, H, 64, D), torch.tensor([0])),
            str(out / "gpt.onnx"), opset_version=17, do_constant_folding=True, dynamo=False,
            input_names=["embeds", "cache", "past_len"], output_names=["hidden", "logits", "cache_out"],
            dynamic_axes={"embeds": {1: "S"}, "cache": {3: "M"}, "hidden": {1: "S"}, "cache_out": {3: "M"}},
        )
        print(f"gpt.onnx written ({(out / 'gpt.onnx').stat().st_size / 2**20:.0f} MB)", flush=True)
        torch.onnx.export(
            voc, (torch.randn(1, 50, gpt.model_dim), spk0),
            str(out / "hifigan.onnx"), opset_version=17, do_constant_folding=True, dynamo=False,
            input_names=["latents", "speaker"], output_names=["wav"],
            dynamic_axes={"latents": {1: "T"}, "wav": {1: "N"}},
        )
        print(f"hifigan.onnx written ({(out / 'hifigan.onnx').stat().st_size / 2**20:.0f} MB)", flush=True)
    # The GPU copy: half the memory (it shares a 4 GB laptop GPU with Whisper). The cache stays fp16 on the GPU
    # between steps; its inputs and outputs are all fp16 (the C# side converts the small ones).
    import onnx
    from onnxconverter_common import float16
    half = float16.convert_float_to_float16(onnx.load(str(out / "gpt.onnx")), keep_io_types=False)
    onnx.save(half, str(out / "gpt.fp16.onnx"))
    print(f"gpt.fp16.onnx written ({(out / 'gpt.fp16.onnx').stat().st_size / 2**20:.0f} MB); export took {time.perf_counter() - started:.0f}s", flush=True)
    (out / "gpt.int8.onnx").unlink(missing_ok=True)

if not args.check:
    sys.exit(0)

# ---------------------------------------------------------------- checks
import onnxruntime as ort

texts = [
    "Hello there.", "The meeting is at 3:30 on Tuesday, and it'll take 45 minutes.",
    "I've ticked the reply step on AB-123; Alex's email is answered.", "Dr. Smith paid $20.50 & left 100,000 notes @ 5% off #1.",
    "It's the 21st time, isn't it? 2026 or 1,001 or 12.5", "Okay — done. Anything else?", "naïve café résumé", "",
]
ref = {t: model.tokenizer.encode(t.strip().lower(), lang="en") for t in texts}
(out / "tokens.json").write_text(json.dumps([{"text": t, "ids": ids, "clean": model.tokenizer.preprocess_text(t.strip().lower(), "en")}
                                             for t, ids in ref.items()], indent=1, ensure_ascii=False), encoding="utf-8")
print("tokens.json written", flush=True)
meta = json.loads((out / "xtts.json").read_text(encoding="utf-8"))


def table(name):
    return np.fromfile(out / f"{name}.bin", dtype="<f4").reshape(meta["tables"][name])


text_emb, text_pos, mel_emb, mel_pos = (table(n) for n in ("text_emb", "text_pos", "mel_emb", "mel_pos"))


def prefix_for(ids):
    tt = [meta["start_text"]] + ids + [meta["stop_text"]]
    return np.concatenate([latent0.numpy()[0], text_emb[tt] + text_pos[: len(tt)], (mel_emb[meta["start_audio"]] + mel_pos[0])[None]])[None].astype("f4")


cpu = ort.InferenceSession(str(out / "gpt.onnx"), providers=["CPUExecutionProvider"])
dml_opts = ort.SessionOptions()
dml_opts.enable_mem_pattern = False   # DirectML wants these two this way
dml_opts.execution_mode = ort.ExecutionMode.ORT_SEQUENTIAL
dml = ort.InferenceSession(str(out / "gpt.fp16.onnx"), dml_opts, providers=["DmlExecutionProvider"])
voc_dml = ort.InferenceSession(str(out / "hifigan.onnx"), dml_opts, providers=["DmlExecutionProvider"])
prefix = prefix_for(ref[texts[1]])
with torch.no_grad():
    want = gpt.final_norm(gpt.gpt(inputs_embeds=torch.from_numpy(prefix)).last_hidden_state).numpy()
M = meta["cache_len"]
zeros32 = np.zeros((L, 2, H, M, D), "f4")
emb1 = (mel_emb[17] + mel_pos[1])[None, None].astype("f4")
with torch.no_grad():
    want1 = gpt.final_norm(gpt.gpt(inputs_embeds=torch.from_numpy(np.concatenate([prefix, emb1], 1))).last_hidden_state)
    want_logits = gpt.mel_head(want1[:, -1]).numpy()
for name, sess, dtype in (("fp32 cpu", cpu, "f4"), ("fp16 dml", dml, "f2")):
    hid, logits, cache = sess.run(None, {"embeds": prefix.astype(dtype), "cache": zeros32.astype(dtype), "past_len": np.array([0])})
    hid1, logits1, _ = sess.run(None, {"embeds": emb1.astype(dtype), "cache": cache, "past_len": np.array([prefix.shape[1]])})
    hid, hid1, logits1 = hid.astype("f4"), hid1.astype("f4"), logits1.astype("f4")
    print(f"{name}: prefix |hidden - torch| {np.abs(hid - want).max():.2e}; step |hidden| {np.abs(hid1[0, -1] - want1[0, -1].numpy()).max():.2e}, "
          f"|logits| {np.abs(logits1 - want_logits).max():.2e}, top code {logits1.argmax()} vs {want_logits.argmax()}", flush=True)
lat = torch.from_numpy(want[:, -40:].copy())
with torch.no_grad():
    w_t = model.hifigan_decoder(lat, g=spk0).squeeze().numpy()
w_o = voc_dml.run(None, {"latents": lat.numpy(), "speaker": spk0.numpy()})[0][0]
print(f"hifigan dml: {len(w_o)} vs {len(w_t)} samples, max diff {np.abs(w_o[: len(w_t)] - w_t[: len(w_o)]).max():.2e}", flush=True)


def sample(logits, seen, temperature, rng):
    x = logits[0].astype("f8")
    for s in seen:
        x[s] = x[s] * meta["repetition_penalty"] if x[s] < 0 else x[s] / meta["repetition_penalty"]
    x = x / temperature
    kth = np.sort(x)[-meta["top_k"]]
    x[x < kth] = -np.inf
    order = np.argsort(x)                                # ascending, like HF's TopP
    probs = np.exp(x[order] - x[order].max()); probs /= probs.sum()
    drop = np.cumsum(probs) <= 1 - meta["top_p"]
    drop[-1] = False
    x[order[drop]] = -np.inf
    probs = np.exp(x - x.max()); probs /= probs.sum()
    return int(rng.choice(len(probs), p=probs))


# The whole loop as the C# side runs it: the cache never leaves the GPU (IO binding), sampling on the CPU.
def speak(text, temperature=1.5, seed=0):
    rng = np.random.default_rng(seed)
    ids = model.tokenizer.encode(text.strip().lower(), lang="en")
    seen = {1, meta["start_audio"]}     # HF penalises every id in input_ids: the fake prefix ids (1) and the start code
    cache, filled = None, 0             # the first step's (empty) cache is copied up from the CPU, then lives on the GPU
    emb = prefix_for(ids)
    lat, codes = [], []
    t0 = time.perf_counter()
    for i in range(meta["max_gen"] + 1):
        b = dml.io_binding()
        b.bind_cpu_input("embeds", emb.astype("f2"))
        if cache is None:
            b.bind_cpu_input("cache", np.zeros((L, 2, H, meta["cache_len"], D), "f2"))
        else:
            b.bind_ortvalue_input("cache", cache)
        b.bind_cpu_input("past_len", np.array([filled]))
        b.bind_output("hidden", "cpu")
        b.bind_output("logits", "cpu")
        b.bind_output("cache_out", "dml", 0)
        dml.run_with_iobinding(b)
        hid, logits, cache = b.get_outputs()
        filled += emb.shape[1]
        lat.append(hid.numpy()[0, -1].astype("f4"))
        c = sample(logits.numpy().astype("f4"), seen, temperature, rng)
        codes.append(c)
        if c == meta["stop_audio"]:
            break
        seen.add(c)
        emb = (mel_emb[c] + mel_pos[i + 1])[None, None].astype("f4")
    gen_s = time.perf_counter() - t0
    latents = np.stack(lat)[None].astype("f4")
    t0 = time.perf_counter()
    wav = voc_dml.run(None, {"latents": latents, "speaker": spk0.numpy()})[0][0]
    voc_s = time.perf_counter() - t0
    with torch.no_grad():
        ct = torch.tensor([codes])
        want = gpt(torch.tensor([ids]), torch.tensor([len(ids)]), ct, torch.tensor([ct.shape[-1] * gpt.code_stride_len]),
                   cond_latents=latent0, return_attentions=False, return_latent=True).numpy()
    secs = len(wav) / 24000
    print(f"  {len(codes)} codes ({gen_s / len(codes) * 1000:.0f} ms each), {secs:.1f}s of audio, vocoder {voc_s:.2f}s, "
          f"real-time factor {(gen_s + voc_s) / secs:.2f}; latents {latents.shape[1]} vs torch {want.shape[1]}, "
          f"max diff {np.abs(latents[0, : want.shape[1]] - want[0, : latents.shape[1]]).max():.2e}", flush=True)
    return wav


import wave
speak("Warm up.")
lines = ["The meeting is at three thirty on Tuesday, and it'll take about forty five minutes. Anything else?",
         "I've ticked the reply step, so that task is finished and moved to completed."]
for i, line in enumerate(lines):
    wav = speak(line, seed=i)
    pcm = (np.clip(wav, -1, 1) * 32767).astype("<i2")
    with wave.open(str(here.parent / "tts-trial" / f"onnx-dml-{i}.wav"), "wb") as w:
        w.setnchannels(1); w.setsampwidth(2); w.setframerate(24000); w.writeframes(pcm.tobytes())
print("done", flush=True)
