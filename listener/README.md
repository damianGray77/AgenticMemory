# Voice listener

An always-on ambient voice daemon for the claude_memory system: it transcribes the room, tags each
utterance with the speaker's voice, writes percepts into the memory database, answers when addressed
("Claude, ..."), notices salient moments with a small background brain, and queues spoken work
requests into `voice_tasks` for a main session to pick up. Each speech clip is kept as a WAV for
labelling (see Voice identification below); the database holds text and voiceprints.

`src\` here is a **template**, like everything else in this repo: `{{USER_NAME}}` /
`{{USER_NAME_LOWER}}` and the path tokens are filled on install. `install.ps1` renders the source
into `C:\Tools\listener` (`-ListenerRoot` to move it), seeds `listener.json` from the template once
(then never overwrites it), builds `bin\Listener.exe` when the dotnet SDK is present, and builds
`bin\voiceid.dll` and `bin\VoiceLabeller.exe` when Visual Studio's C++ tools are; pass
`-RegisterListenerTask` to also create and start the at-logon task, or `-SkipListener` to leave the
listener out entirely. Steps 1, 3 and 5 below are what install.ps1 automates -- the models (step 2)
and voice enrollment (step 4) are always manual.

## What is deliberately NOT in the repo

- **`models\`** (~1.9 GB of ONNX/GGML binaries) -- fetch per the table below, or copy the folder
  from a machine that already runs the listener. The one exception is the home-built describer's
  `describer.model`, which is ours: it is in the repo (`describer\describer.model`), and
  `install.ps1` copies it into `models\` when none is there.
- **`voices\`** (enrolled voiceprints) -- personal biometrics, and they encode each machine's own
  microphone anyway. Re-enroll on every machine.
- **`listener.json`** -- its `Prompt` carries personal names and project jargon. Start from
  `listener.template.json`.

## Setup

1. Fill the tokens: copy `src\` to `C:\Tools\listener\src`, replacing `{{USER_NAME}}` with your
   name (e.g. `Damian`), `{{USER_NAME_LOWER}}` with its lowercase (`damian`), and the path tokens
   with their values (`{{DB_PATH_WIN}}` -> the memory database path). Copy
   `listener.template.json` to `C:\Tools\listener\listener.json` and fill it the same way, except
   that its `{{DB_PATH_JSON}}` is the database path with every backslash doubled, as a JSON string
   needs (`C:\\Users\\...`); put the names and jargon you want transcribed correctly in `Prompt`
   (used by the Whisper engine only).
2. Models into `C:\Tools\listener\models` (easiest: copy the whole folder from an existing machine):

   | Path | What | Source |
   |---|---|---|
   | `parakeet\` (631 MB) | Speech-to-text: NVIDIA Parakeet TDT 0.6B v2, int8 | [sherpa-onnx releases](https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8.tar.bz2) -- extract so `encoder.int8.onnx`, `decoder.int8.onnx`, `joiner.int8.onnx`, `tokens.txt` sit directly in `parakeet\` |
   | `ggml-silero-v6.2.0.bin` (1 MB) | Voice activity detection | [ggml-org/whisper-vad on Hugging Face](https://huggingface.co/ggml-org/whisper-vad) |
   | `ggml-large-v3-turbo-q5_0.bin` (548 MB) | Optional alternate STT: Whisper (`"Model": "ggml-large-v3-turbo-q5_0.bin"`) | [ggerganov/whisper.cpp on Hugging Face](https://huggingface.co/ggerganov/whisper.cpp) |
   | `wespeaker_en_voxceleb_resnet34_LM.onnx` (26 MB) | Speaker voiceprints | [sherpa-onnx speaker-embedding models](https://github.com/k2-fsa/sherpa-onnx/releases/tag/speaker-recongition-models) |
   | `kokoro\` (384 MB) | Text-to-speech (Kokoro v1.0, 54 voices) | [sherpa-onnx TTS models](https://github.com/k2-fsa/sherpa-onnx/releases/tag/tts-models) (kokoro-en-v1.0) |
   | `minilm\` (87 MB) | Sentence embeddings (salience novelty + addressee) | all-MiniLM-L6-v2 ONNX export + `vocab.txt` |
   | `yamnet\` (16 MB) | Non-speech sound labels | YAMNet ONNX export + `yamnet_class_map.csv` |
   | `describer.model` (17 MB) | The home-built describer: the `home-trained` candidate and the speech gate (both off without it) | In the repo (`describer\describer.model`); `install.ps1` copies it here. Or train your own with `describer.exe` (below) |
   | `gtcrn\` (0.5 MB) | Optional speech-only denoiser (`DenoiseSpeech`) | sherpa-onnx `speech-enhancement-models` release (`gtcrn_simple.onnx`) |

3. Build and install:

   ```powershell
   dotnet publish C:\Tools\listener\src -c Release -o C:\Tools\listener\bin
   powershell -File C:\Tools\listener\voiceid\build.ps1 -OutDir C:\Tools\listener\bin -Test   # optional, needs MSVC
   powershell -File C:\Tools\listener\describer\build.ps1 -OutDir C:\Tools\listener\bin -DllOnly   # optional, needs MSVC
   ```

4. Enroll voices (read the sentences it prompts; ~30 s each). One fingerprint per microphone --
   `Identify` scores against all of them and takes the best:

   ```powershell
   C:\Tools\listener\bin\Listener.exe enroll <your lowercase name>
   C:\Tools\listener\bin\Listener.exe enroll <name> <mic-variant>     # e.g. "laptop"
   C:\Tools\listener\bin\Listener.exe enroll-tts claude               # its own TTS voice, digitally
   ```

5. Run it as a scheduled task at logon: `install.ps1 -RegisterListenerTask` registers it (through
   `conhost.exe --headless`, so no console window opens; with no time limit, since a plain
   `schtasks /create` task is stopped after 72 hours; on battery too; restarted a minute after a
   crash) and starts it. Logs land in `C:\Tools\listener\logs\listener_YYYYMM.log`.

   Redeploys must stop the daemon first, or publish fails with the executable locked. Run
   `schtasks /end /tn ClaudeListener` and then `Stop-Process -Name Listener`. The `/end` alone
   only stops the `conhost` wrapper, and `Listener.exe` keeps running. `install.ps1` does both.

## Settings worth knowing

- `Model`: `"parakeet"` (a folder = sherpa-onnx NeMo transducer; does not hallucinate, no prompt
  biasing) or a `ggml-*.bin` file (= Whisper; honors `Prompt`, hallucinates on junk audio).
- `AddresseeMode`: start in `"shadow"` -- the wake word always works, while the learned
  am-I-being-addressed detector trains silently from real exchanges; flip to `"live"` once its
  logged shadow scores look right.
- `SpeakerThreshold` 0.72 is the match bar; `SpeakerStick*` keeps a far-field monologue from
  flip-flopping between named and `other`; `SpeakerSplit*` cuts a stretch where the voice changes
  mid-stretch.
- `SpeakerDecider` says who names the voices in `percepts.speaker`: `"enrolled"` (the fingerprints
  in `voices\`), `"trained"` or `"home"` (that trained candidate, below), or `"auto"` (the default):
  whichever candidate clearly beats the one naming the voices now on the same labelled clips (its
  trust's lower bound above the other's share, over at least 30 of the newest 200 clips both guessed
  before you labelled them; the largest lead wins when two do). The fingerprints come back the same
  way if they clearly beat it. The log says each time it changes hands. Claude's own voice is always the fingerprints' call. A trained guess under
  `SpeakerTrainedBar` (0.70) is tagged `other`. The trained candidate's tags are its classes in
  lower case: a name, `other`, or `not speech` (heard as a sound, below; never answered).
  Only your own voice wakes the responder (with `ResponderRequireKnown`); every other name is
  treated as `other` is. When the trained candidate is only unsure (under the bar), the
  fingerprints' call stands for that gate: the tag says `other`, but your speech is still answered
  if the fingerprints say it is you (at 0.70 the trained candidate names you on about a third of
  your clips, and is almost never wrong when it does).
- `VadThreshold` (0.5, Silero's own default) and `SpeechGate*`: what reaches the speech model.
  Silero VAD finds the speech and cuts the stream at its pauses. It lets through a lot that is not
  speech: on one machine, two thirds of the clips labelled after two days were `Not speech` (the TV,
  a game, music, the room). The speech gate stands behind it. It is a two-class layer
  (`Speech`, `Not speech`) over the home-built describer's prints, trained on every labelled clip
  but `Unclear`, short clips included, and retrained a minute after the labels change. A clip it
  gives `SpeechGateBar` (0.90) or more of being not speech is heard as a sound (below), never as
  words. It is still transcribed, but only for the labelling window, where it is kept with that text
  so labelling it corrects the gate and any words in it can be put right. On
  those labels (trained on the earlier 60%, tested on the later 40%), 0.90 turned away 76% of the
  noise and 1.8% of the speech (7 of 385 clips, none addressed to Claude); 0.95 turned away 62% and
  0.8%. The gate never acts during a conversation, or before it has been trained (it needs the
  home-built describer). With it on, a lower `VadThreshold` (0.35 on that machine) hears quieter,
  farther speech, and the gate turns away the extra noise that lets in. The sound tagger hears
  the whole room either way.
- Clips that are not speech are heard as sounds. A clip the gate turns away, one the trained
  candidate tags `not speech`, one the speech model finds no words in, and one whose whole text is
  a `HallucinationFilter` phrase or a repetition loop each become a `sound` percept named by YAMNet
  for that clip alone ("Music", "Speech; Music", or "unidentified sound"), whatever its length:
  the strongest labels at or above `SoundThreshold`, else the single strongest at 0.05 or more.
  Only room tone (`ClipSoundIgnore`) is left out, so "Speech" here means voices too faint or muddy
  to make out. The speech model's words stay with the clip in the labelling window, never in the
  percept. A change of sound from one such clip to the next adds a scene change's salience; the
  same sound again adds none. On one machine, 200 such clips from a day came out 40% "Speech", 30%
  "Music", the rest animals, a heartbeat, a car and the like. Separately, the sound tagger still
  writes one `sound` percept per change of the room's scene, held `SoundHoldSeconds` (10 s).
- `Playing*`: what this machine is playing. The microphone hears a video's narrator and a person
  in the room the same way, so the listener also watches its own speakers. Windows keeps a level meter
  for each app's sound on each output device. Every half second the listener reads them all; an app
  counts as playing once it has been audible for `PlayingMinSeconds` (2 s: a notification ping is not
  a film) and until `PlayingHoldSeconds` (10 s) after it last was. Each change of what is playing, or
  of a playing window's title, writes a `sight` percept ("Playing: Firefox: Human evolution
  documentary - YouTube; World of Warcraft", or "Nothing playing") and counts as a change of scene
  for noticing. The noticer gets the last one before its window. The voice brain's room context ends
  with what is playing now. Both are told that voices matching a playing video or game most likely
  come from it, whatever name they are tagged with. Only meters and window titles are read: no
  audio, no pictures. Browsers and chat apps play sound from a helper process; the title comes from
  the parent process of the same name, and for a browser it is the front tab, usually but not always
  the one playing. The listener's own voice and Windows' system sounds are never counted, and it
  keeps to the MUTE file like the microphone does. `PlayingIgnore` names apps never reported: by
  default the audio mixers that re-play every other app's sound (Elgato Wave Link, VoiceMeeter).
  Add any app whose titles should stay off the log. On one machine it costs about 0.5% of one
  CPU core. `Listener.exe playing [seconds]` prints every app's meter and the name it would get,
  then each change for the seconds given, and writes nothing.
- The self-hearing protections (it leaves the mic open while speaking, for barge-in) are not
  settings: while its TTS plays plus a 4 s echo tail (counted from when the speech was heard, not
  from when its transcription finished), anything scoring close to its own voiceprint is tagged
  `claude` and never answered -- and so is anything that mostly repeats, word pairs in order, what
  it said aloud in the last 30 s, whatever the voiceprint says.
- `ReflectionAsks*`: when an open reflection thread turns on something only you can settle,
  the reflection pass queues one spoken question in `reflection_asks`. The listener puts the oldest
  waiting one at a quiet moment (20 s without speech, your voice heard in the last
  `ReflectionAskPresenceMinutes`), at most one per `ReflectionAskGapHours`, and stores the first
  reply as the row's `answer` for the next pass. Any question asked aloud, the noticer's included,
  now reaches the voice brain together with the reply, so a short answer makes sense to it.
- `DenoiseSpeech` / `DenoiseModel` / `DenoiseMix` (off by default): speech-only cleanup. A small
  denoiser (sherpa-onnx GTCRN, `gtcrn_simple.onnx`, ~0.5 MB, from the sherpa-onnx
  `speech-enhancement-models` release, into `models\gtcrn\`) runs on each clip the VAD called
  speech, just before the speech model. The sound tagger and speaker ID still hear the raw room.
  Measure before switching it on: on one machine (XLR mic, game and music on) a read passage
  scored 5.9% word errors as heard, 10.3% half-denoised and 14.7% denoised, so it stays off there.
- `HotwordsEnabled` / `Hotwords` / `HotwordScore` (off by default): decode-time biasing for
  Parakeet. The decoder switches to beam search and gives each candidate reading a bonus for every
  word piece of a hotword it follows, so a close call ("Claude" vs "Floyd") tips toward the hotword
  while clear speech still decides. Nothing rewrites the text afterwards. sherpa-onnx needs a
  sentencepiece vocabulary to spell the hotwords, which the Parakeet export lacks; the transcriber
  builds a stand-in from `tokens.txt` in a temp file at load. On synthetic speech in white noise
  (6 Kokoro voices), `Claude` at 1.0 cost nothing on clean audio and at 0 dB caught 20 of 24
  wake words against 9 without it. Its false hits were mostly "Clyde", a near-homophone. At 1.5,
  "clawed" started turning into Claude, and 3.0 turned plenty of words into it. On a real voice
  (one machine, two `asr-test` readings) plain decoding already caught every Claude it heard
  cleanly. At 1.0, "Clyde", "clawed" and "Claire" all became Claude, so it stays off there.
  Synthetic noise flatters it; measure on your own voice before turning it on.
- `Listener.exe asr-test [seconds]` measures the speech path. It shows a passage and records you
  reading it from one Enter to the next, so no countdown or after-room gets in. `seconds` is only
  the limit. The recording stays in memory, and the daemon is muted meanwhile. It reports the word
  error rate as heard, with `Hotwords`, denoised, and half-and-half. It also reports how many of the
  passage's five Claudes came through, how many turned up where none was said, and whether the
  look-alikes (Pink Floyd, clouds, Clyde, clawed) stayed themselves. Run it after any mic, gain or
  room change, and before switching `HotwordsEnabled` or `DenoiseSpeech` on.
- `Listener.exe mic-test [seconds] [folder]` records one reading three ways at once, to hear what
  each step between the mic and a saved clip does: `1-as-recorded-48k.wav` (the mic as any app
  gets it), `2-listener-16k.wav` (converted to the 16 kHz the listener hears) and `3-lifted-16k.wav`
  (with the quiet-speech lift, as clips are saved). It prints the speech and room levels before and
  after the lift. Nothing is muted, so the daemon keeps its own clip of the reading to compare.

## Voice identification: clips and the labelling window

Stage 1 of teaching the listener whose voice is whose from your own corrections. Every speech percept's
clip is now kept, as a 16 kHz mono 16-bit WAV, so raw audio does reach disk -- about 115 MB per hour
of speech, under `clips\yyyy-MM-dd\<percept id>.wav` beside the listener (`ClipFolder` to move it).
Each clip gets a row in `voice_clips` (heard text, duration, the 256-number voiceprint) and, before
anyone labels it, a guess from each candidate in `voice_guesses`:

- `wespeaker-enrolled` -- the enrolled-voiceprint match as it stood before the self/echo/stick rules;
- `wespeaker-learned` -- one running average voiceprint per owner (`voice_profiles`), learned from the
  clips you identify, with a bar per voice set from how its own and other voices' clips have scored;
  anything below every bar is `Other`;
- `wespeaker-trained` -- one softmax layer over the voiceprint (`VoiceHead.cs`), trained on every
  identified clip, with each owner of 5+ clips a class (`Not speech` and `Other` included), all
  classes weighted equally. It retrains within a minute of the labels changing (in under a second),
  and then guesses every open clip that has no trained guess yet. Tested on the first labels (each
  voice's later clips guessed from its earlier ones), it got 84% right against 72% for the averages,
  and named 33% of noise clips as a person where every other candidate named nearly all of them;
- `home-trained` -- the same softmax layer over the home-built describer's voiceprint (below), kept
  in `voice_prints` per model, so it is trained and rated on its own;
- `live` -- what `percepts.speaker` actually got: the enrolled match, or a trained candidate's
  once it is trusted (`SpeakerDecider`), after the self/echo/stick rules;
- `gate` -- the speech gate (`SpeechGate*`, above): `Speech` or `Not speech`, rated on just that.
  The clips it turned away are in the list too, with no text and no other guess but `home-trained` (on a second or more).

Clips under 1 s are kept with a home-built print for the gate, but get no WeSpeaker voiceprint and
no voice guess. Each candidate's trust rating is the
share right over the newest 200 labelled clips it guessed before they were labelled (every guess is
made before its label, so each is an honest test), with a 95% lower bound. `Other` and `Not
speech` count as one answer, "not a known voice"; `Split` and `Unclear` clips are not counted. A
random share of clips (`ClipScoreShare`, 1 in 10) are *score clips*, listed on their own in the
window. The averaging, the decision rule and the rating live in `voiceid\` (C++, plain C
interface): `voiceid.dll` for the listener, statically linked into the window.

Unlabelled clips and their files expire with `RetentionDays`. Identified clips keep their audio
unless `ClipDeleteLabelledAudio` is true, which deletes the WAV once learned and keeps the
voiceprint. `ClipsEnabled: false` turns the whole store off.

**`bin\VoiceLabeller.exe`** lists the clips not yet identified, newest first, with each candidate's
guess and score, and the text. Nothing plays until you press **Play** (or `Ctrl+Space`; `Esc` stops). The owner
box offers the names already used and is prefilled from the label or the enrolled guess. Correct the
text if speech-to-text got it wrong, then **Identified** (`Ctrl+Enter`); **Save** (`Ctrl+S`) keeps
the change but leaves the clip open. **Not speech** (`Ctrl+N`) marks clips with no voice in them
(music, TV, noise) as done: they teach the trained candidate what noise sounds like, and the
averages nothing. **Unclear** (`Ctrl+U`) marks speech whose voice you cannot tell (too muddy, too far) as
done: it teaches nothing and is never rated, so muddy speech does not teach that voices are noise.
**Words unclear** (`Ctrl+W`) identifies the voice in the owner box but marks the words as not known
(`voice_unclear_text`): the clip teaches the voice candidates, and its text is never taken as
checked. Changing its text, or un-identifying it, takes the mark off. Select a run (shift/ctrl-click, or From/To times such as
`21:10`) to identify several at once; with the owner box empty, each takes its own prefill. The
*Identified* view lets you relabel or un-identify, and the averages are rebuilt exactly from the
stored voiceprints. The ratings line at the bottom shows each candidate's trust and count.

A clip with two people in it can be **split** by hand. The strip under the list shows the selected
clip's sound: click to set where Play starts, double-click to put a cut there (right-click a cut
to take it out), then **Split**. Each part becomes a clip of its own (`<clip>.p1.wav`, ... beside
the original, linked in `voice_splits`), with the original's text to trim and its own owner.
`Listener.exe clip-prints <db> <clip id> [...]` gives the parts their voiceprints and guesses; the
window runs it for you. The original is then shown as owner `Split` and is never learned or
scored. Un-identifying it (from *All clips* or *Identified*) undoes the split: the parts, their
labels and their files are deleted, and the original is open again.

It
opens `--db <path>`, else `%CLAUDE_MEMORY_DB%`, else `Database` from `listener.json`, and is safe
to use while the daemon runs (busy timeout, short transactions).

Building: `voiceid\build.ps1 -OutDir C:\Tools\listener\bin -Test` needs Visual Studio or the Build
Tools with the "Desktop development with C++" workload; install.ps1 runs it after the dotnet
publish and warns (the listener still runs, with no learned guesses) when the tools are missing.

`Listener.exe replay <wav> [...]` feeds recorded 16 kHz mono WAVs through the live path at real
time. It writes real percepts and clips to the configured `Database`, and the responder, noticer
and worker act on them as usual, so run it from a copy of the listener folder whose
`listener.json` points at a database copy with those switched off.

All the defaults here (the 1-in-10 share, the 200-clip window, the 0.72 fallback bar and spread
rule) are provisional, to be settled by measurement on real voices.

## The home-built describer

The installed describer (WeSpeaker, through sherpa-onnx) turns a clip into a 256-number voiceprint
and was trained by someone else on other people's audio. `describer\` is its home-built
replacement, written from scratch with no dependency beyond Windows and, for training on the
graphics card, the CUDA toolkit. It is trained on the graphics card and runs on the NPU. It joins the listener as one more candidate, `home-trained`, with
its own trust rating, and names the voices only if it earns it (`SpeakerDecider`).

In the listener:

- `describer.dll` (built by `describer\build.ps1 -DllOnly`, needs nothing but Windows and an AVX2
  processor) sits in `bin\`. `HomeDescriber` in `listener.json` names the model under `models\`
  (default `describer.model`); with no model there, the candidate is simply off.
- `describer\describer.model` (17 MB, tag `home-459c1cd1f696`) is the trained model, and
  `install.ps1` puts it in `models\`. It was trained on LibriSpeech's 960 hours (2,338 readers),
  with one machine's room noise mixed under the speech. LibriSpeech is by Panayotov, Chen, Povey
  and Khudanpur (ICASSP 2015), from LibriVox audiobooks, under CC BY 4.0
  ([openslr.org/12](https://www.openslr.org/12)). The model holds weights only, no audio.
- It runs on the NPU when the machine has one that takes it (`HomeDescriberOnNpu`, on by
  default; the log's "home-built describer" line says where it runs), else on one CPU core.
- Each clip gets a home-built print beside the WeSpeaker one, in `voice_prints` (clip, model tag,
  print). Clips under a second get one too, down to 0.2 s, but only the speech gate uses those.
  Voices are told apart on a second or more. The tag is `home-` and the start of the model file's
  SHA-256, so a retrained model never mixes with an old one's prints. NPU and CPU prints agree to
  a cosine of 0.99999, so they share the tag.
- In the background the daemon gives earlier clips their prints from their WAVs (newest first, up
  to 50 s a minute), then trains `home-trained` on them as it does `wespeaker-trained`.
- Clips heard before it was installed are already labelled, so their guesses would not be honest
  tests: its rating, and any hand-over to it, build from the clips you label after.

Scored the same way as WeSpeaker on 1,191 labelled clips (same head, three splits, a quarter held
out), on one machine the first full model got the top guess right more often for every voice (the
owner 89% vs 83%, a second regular voice 87% vs 71%, Not speech 83% vs 73%) and, at the 0.70 bar,
named far more of them.

- `flac.cpp`: a FLAC decoder for the public speech collection (LibriSpeech). Every FLAC file
  stores the MD5 of its own audio, so `describer flac-test <dir>` proves each decode exact.
- `features.cpp`: 80 log mel-band energies every 10 ms over 25 ms windows. The same code
  prepares the collection and the listener's clips. `describer prep <dir> <out>` writes a
  collection once, one byte per value (`<out>.feat`, indexed by `<out>.tsv`), so training never
  touches audio again.
- `net.cpp`: a time-delay network. Each layer is one matrix multiply over spliced neighbouring
  frames, followed by ReLU and batch normalisation. Mean-and-spread pooling over time and one
  layer give the voiceprint, trained with an additive-margin softmax over the collection's
  readers, so prints compare by cosine.
- `cpu_backend.cpp` / `cuda_backend.cu`: the same operations on the CPU (the reference) and on the
  graphics card. Checks to run before any long training:
  - `describer gradcheck` tests every gradient against finite differences;
  - `describer compare` tests one GPU training step against the CPU.
- `train.cpp`: `describer train <store> <model> [key value]...`.
  - Each step takes random 2-second crops, a random reader each time.
  - It can mix the room's own sounds under the speech (`noise <store>`), using a noise store
    made by `describer noise-prep` from clips labelled Not speech.
  - It runs below normal priority. With `pause-for <program.exe>` it pauses (with a checkpoint)
    while that program's window is in front; nothing pauses it by default.
  - The feature store is mapped rather than read in, so the 960-hour one (28 GB) takes memory only
    as training touches it.
- `npu.cpp`: the five frame layers on the NPU, through DirectML (part of Windows), as one
  float16 graph of 214 frames, compiled at load (about 0.2 s). What the Intel NPU's driver
  takes shaped it:
  - no float32;
  - no single operators, only compiled graphs;
  - convolutions only with weights DirectML holds;
  - no batch normalisation, no ReLU on its own, no dilation.

  So each layer is a plain convolution over its whole span (zeros between the taps) with ReLU
  fused, and each batch normalisation is folded into the next layer's weights; the last one, the
  pooling and the embedding layer run on the CPU. Longer clips go through in chunks that overlap
  by the receptive field, so the result is exact. The graph's commands are recorded once and
  re-run (recording a dispatch cost this driver milliseconds of CPU). Each graph costs the
  driver's compiler about 40 MB, and one size ran as fast as four.

  On one machine (Intel AI Boost, Core Ultra 9 285K), over 1,191 clips:

  | | NPU | one CPU core |
  |---|---|---|
  | The network, per clip | 8.5 ms | 20 ms |
  | Whole process CPU, per clip (WAV reading and features included) | 4.7 ms | 20 ms |
  | Memory added to the process, in use / reserved | 124 / 97 MB | 14 / 15 MB |

  The listener and `prints` load a model for prints only: no training buffers, no classifier,
  and the activations are freed after each print.
- `clips.cpp`: `describer prints <model> <list> <out> [cpu|npu]` makes voiceprints for the
  listener's WAV clips, so both describers can be scored on the same labelled clips.

Build: `describer\build.ps1 -OutDir <dir>` (MSVC, plus nvcc for the graphics card backend unless
`-NoCuda`). Collections, feature stores and models are large and stay outside the repo (on F:).

## The task worker

A spoken work request (the voice brain's `[TASK]` hand-off) is not just queued on `voice_tasks` --
the daemon runs it, one at a time, in its own one-shot headless Claude session (`Worker.cs`):
`claude -p` in **auto permission mode with prompts auto-denied**, so it can read files, query the
memory database and run skills on its own, while anything that would need interactive approval is
refused rather than hung (the prompt tells it to report what was denied). The result is spoken at
the next quiet moment and saved on the row with the session id; `claude --desktop --resume
<session id>` opens any run as a full session in the Claude desktop app. Tasks queued while the
daemon was down are swept at startup (7-day cutoff). `WorkerEnabled` / `WorkerModel` /
`WorkerTimeoutMinutes` in `listener.json`; the allow list lives in `worker-settings.json` (the
voice brain's read-only one is `voice-settings.json`).

### Tools only your machine has

The source names only the tools every install has (the memory database and its skills). Anything
else you want the voice brain or the worker to reach for -- a script over your own task list, a
skill for one of your apps -- goes in `listener.json`, so it never ships to anyone without it:

- **`ResponderTools`** -- a paragraph added to the voice brain's instructions: what quick read-only
  lookup it can make and the exact command. For example: `For my task list (what's overdue, due
  today), run: python -I "C:\path\to\todo.py" list`.
- **`WorkerTools`** -- a line added to each task worker's ground rules: which skills it may use
  and when. For example: `/todo-handoff starts a session on a task from my list -- when I ask to
  hand one off, run it rather than doing the work yourself.`

Both are empty by default, and a change takes effect when the daemon restarts. Commands the voice
brain runs still need a matching allow rule in `voice-settings.json`.
