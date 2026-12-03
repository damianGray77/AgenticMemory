# Voice listener

An always-on ambient voice daemon for the claude_memory system: it transcribes the room, tags each
utterance with the speaker's voice, writes percepts into the memory database, answers when addressed
("Claude, ..."), notices salient moments with a small background brain, and directs your Claude
Code sessions by voice through the Claude desktop app: it starts new ones, talks to the ones you
have, answers their questions as you, and tells you when one waits on a permission, which you
answer on the screen (see Driving the Claude desktop app below). Each speech clip is kept as a
WAV for labelling (see Voice identification below); the database holds text and voiceprints.

`src\` here is a **template**, like everything else in this repo: `{{USER_NAME}}` /
`{{USER_NAME_LOWER}}` and the path tokens are filled on install. `install.ps1` renders the source
into `C:\Tools\listener` (`-ListenerRoot` to move it), seeds `listener.json` from the template once
(then never overwrites it), builds `bin\Listener.exe` when the dotnet SDK is present, and builds
`bin\VoiceLabeller.exe`, `bin\voiceid.dll` and `bin\describer.dll` when Visual Studio's C++ tools
are; pass `-RegisterListenerTask` to also create and start the at-logon task, or `-SkipListener` to
leave the listener out entirely. Steps 1, 3 and 4 below are what install.ps1 automates -- the
downloaded models (step 2) are always manual.

## What is deliberately NOT in the repo

- **`models\`** (~1.9 GB of ONNX/GGML binaries) -- fetch per the table below, or copy the folder
  from a machine that already runs the listener. The one exception is the home-built describer's
  `describer.model`, which is ours: it is in the repo (`describer\describer.model`), and
  `install.ps1` copies it into `models\` when none is there.
- **Clips and labels** (`clips\`, and the voice tables in the database) -- personal biometrics.
  Each machine learns its own voices from its own labels.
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
   | `kokoro\` (384 MB) | Text-to-speech (Kokoro v1.0, 54 voices) | [sherpa-onnx TTS models](https://github.com/k2-fsa/sherpa-onnx/releases/tag/tts-models) (kokoro-en-v1.0) |
   | `xtts\` (2.4 GB) | Optional text-to-speech: Coqui XTTS-v2 on the GPU (`"TtsEngine": "xtts"`) | Made once by `tts\export_xtts_onnx.py` from the Coqui checkpoint (below) |
   | `minilm\` (87 MB) | Sentence embeddings (salience novelty + addressee) | all-MiniLM-L6-v2 ONNX export + `vocab.txt` |
   | `yamnet\` (16 MB) | Non-speech sound labels | YAMNet ONNX export + `yamnet_class_map.csv` |
   | `describer.model` (17 MB) | The home-built describer: voice naming and the speech gate (both off without it) | In the repo (`describer\describer.model`); `install.ps1` copies it here. Or train your own with `describer.exe` (below) |
   | `gtcrn\` (0.5 MB) | Optional speech-only denoiser (`DenoiseSpeech`) | sherpa-onnx `speech-enhancement-models` release (`gtcrn_simple.onnx`) |

   **The XTTS-v2 voice (optional).** The default voice is Kokoro. To use Coqui XTTS-v2 instead,
   export its ONNX files once. That needs Python, but only for this step: the listener runs the
   exported files itself, in C#, on the GPU through DirectML. Install `coqui-tts`,
   `transformers<5`, `six`, `onnx`, `onnxconverter-common` and `onnxruntime-directml` in a
   throwaway venv, then run `python tts\export_xtts_onnx.py` (add `--check` to compare the ONNX
   graphs against PyTorch and speak a test line). It downloads the Coqui checkpoint, which is under
   the Coqui Public Model License (non-commercial use only), and writes `models\xtts\`.
   `gpt.onnx` (fp32) is only used by `--check`; you can delete it afterwards. Then set
   `"TtsEngine": "xtts"` and, optionally, `"XttsVoice"` (one of the 58 built-in speakers, such as
   `"Maja Ruoho"`), `"XttsTemperature"` and `"XttsSpeed"` (1.33 is a third faster, same pitch). It needs about 2.2 GB of free video memory. If it
   isn't ready, or fails on a line, that line is spoken by Windows' built-in voice (SAPI) instead.

   XTTS speech is streamed: each sentence starts playing about a second after its text arrives,
   while the rest of it is still being made, instead of once the whole sentence is made. On an RTX
   3050 Ti it makes speech at about 0.8x real time, so a 9 s sentence used to wait 7.5 s before its
   first word. HiFi-GAN voices the latents in overlapping windows, and each window is spliced into the
   last where the two agree or the speech is quiet. `Listener.exe xtts-say --stream <text>` times
   it (when the first sound came, whether playback ever caught up with the voice) and scores each
   seam. Add `--no-play` to simulate the playback, or `--silent-device` to feed the sound device
   silence. Each spoken reply's log line says where the wait went: "Reply in 9.1s (streamed, first
   sound at 2.9s: 1.9s for the first sentence, 1.0s to voice it)".

3. Build and install:

   ```powershell
   dotnet publish C:\Tools\listener\src -c Release -o C:\Tools\listener\bin
   powershell -File C:\Tools\listener\voiceid\build.ps1 -OutDir C:\Tools\listener\bin -Test   # the labelling window, needs MSVC
   powershell -File C:\Tools\listener\describer\build.ps1 -OutDir C:\Tools\listener\bin -DllOnly   # voice naming, needs MSVC
   ```

   There is nothing to enroll. Voices are named once you have labelled some clips in
   `VoiceLabeller.exe` (below): the `home-trained` candidate learns them from your labels, at least
   5 clips per voice. Until then every voice is unnamed, and anyone can wake the responder.

4. Run it as a scheduled task at logon: `install.ps1 -RegisterListenerTask` registers it (through
   `conhost.exe --headless`, so no console window opens; with no time limit, since a plain
   `schtasks /create` task is stopped after 72 hours; on battery too; restarted a minute after a
   crash) and starts it. Logs land in `C:\Tools\listener\logs\listener_YYYYMM.log`.

   Redeploys must stop the daemon first, or publish fails with the executable locked. Run
   `schtasks /end /tn ClaudeListener` and then `taskkill /IM Listener.exe /T /F`. The `/end` alone
   only stops the `conhost` wrapper, and `Listener.exe` keeps running; `Stop-Process -Name Listener`
   stops it but leaves its `claude` children (the voice brain, the noticer) running, which `/T`
   takes with it. `install.ps1` stops the listener this way, along with any launcher script in the
   listener folder that would start it again. It restarts the listener after updating the database, because
   the listener checks for its tables only when it starts.

## Settings worth knowing

- `Model`: `"parakeet"` (a folder = sherpa-onnx NeMo transducer; does not hallucinate, no prompt
  biasing) or a `ggml-*.bin` file (= Whisper; honors `Prompt`, hallucinates on junk audio).
- `PauseMilliseconds` and `FlushSeconds`: when you are done speaking. A pause of `PauseMilliseconds`
  (1400) ends a piece of speech, and once `FlushSeconds` (2.0) have passed since you stopped, with
  no new speech, the pieces so far are written up as one percept and answered. Both count from the
  moment you stopped, so the longer of the two (2 s here) is how long you can stop to collect your
  thoughts mid-sentence, and also the least time an answer waits after you finish. The listener
  checks at the moment either one runs out. It used to count the flush from the end of the pause
  (3.4 s in all) and to check only once a second, which added about a second more.
- `AddresseeMode`: start in `"shadow"` -- the wake word always works, while the learned
  am-I-being-addressed detector trains silently from real exchanges; flip to `"live"` once its
  logged shadow scores look right.
- Every rule below that names a voice or decides whether it may be answered lives in one class,
  `src\WhoSpoke.cs`, in the order the rules run. The daemon and `voice-check` (below) both run it.
- Who is speaking (`percepts.speaker`) is the `home-trained` candidate's call (below), once it has
  been trained: its classes in lower case, a name, `other`, or `not speech` (heard as a sound,
  below; never answered). A guess under `SpeakerTrainedBar` (0.70) is tagged `other`. On held-out
  labelled clips, of 68 it named the owner at 0.70 or more, 62 were the owner's.
- Claude's own voice is known by when it plays, not by how it sounds: only the responder speaks it.
  While it speaks (and for a few seconds after, for the echo), a voice the candidate cannot place
  is `claude`, and so is any clip whose words are what Claude just said. Outside that window
  nothing is `claude`: a voice the candidate calls Claude then is a recording or a narrator, and is
  tagged `other`. (No voiceprint managed this. The WeSpeaker fingerprint of Claude's voice, retired
  on 2026-11-29, tagged 158 labelled clips `claude` and every one was Other.)
- Only your own voice wakes the responder (with `ResponderRequireKnown`, once the candidate is
  trained); every other name is treated as `other` is. When the candidate is unsure (under the
  bar) but its top guess is you, your speech still reaches the addressee judgment; the tag stays
  `other`.
- `SpeakerStick*` keeps a far-field monologue from flip-flopping between named and `other`: a
  fragment under the bar inherits the last named voice when its print is close to that voice's
  (`SpeakerStickCosine` 0.40) and the candidate's own top guess is that voice. `SpeakerSplit*` cuts
  a stretch where adjacent pieces' prints fall below `SpeakerSplitCosine` (0.25). Both are measured
  on the home-built prints, whose cosines sit lower than WeSpeaker's did. That is why they have new
  names: an old `SpeakerStickThreshold` or `SpeakerSplitThreshold` in `listener.json` is ignored.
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
  0.8%. The gate acts during a conversation too, so a breath or a stray "okay" after the listener
  asks something (a session report's question) is not taken as the answer; a short reply it
  misjudges goes unanswered, but is kept for labelling. It never acts before it has been trained
  (it needs the home-built describer). With it on, a lower `VadThreshold` (0.35 on that machine) hears quieter,
  farther speech, and the gate turns away the extra noise that lets in. The sound tagger hears
  the whole room either way.
- Clips that are not speech are heard as sounds. A clip the gate turns away, one the home-trained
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
- `DesktopAudio*`: what this machine plays, heard straight from it. A call's far end or a video
  reached the listener only through the speakers, the room and the mic, where a laptop mic's echo
  cancellation fades it out by design. On one machine, the far end of Teams calls lost a median
  4.3 dB over a clip, and the listener's own voice lost 10.8 dB. A voice in the room lost
  nothing. Now a second stream records it digitally with Windows' process loopback: every
  program's sound, on whichever output it plays, and the listener's own (Claude's voice). The two
  are recorded apart and summed, so the stream knows which part came from other programs. With no
  process loopback, the stream falls back to the default output as a whole, the listener's own
  voice in it but not apart.
  - **Mixers are left out.** A mixer such as Elgato Wave Link plays the mic back to the
    headphones, so with it recorded your own voice came in as the machine. Its wake word was
    ignored as the machine's, the mic's real copy was dropped as its echo, and nothing was
    answered. It also plays every other program a second time. The first program in
    `DesktopLeaveOut` that is running (by default the same mixers as `PlayingIgnore`) is left out
    of the stream. Windows leaves out one program per stream, so while a mixer runs the stream is
    one recording of every other program, the listener's own voice in it but not apart, as on the
    whole-device fallback. A mixer that starts, restarts or quits restarts the stream within
    about 15 s. On one machine with Wave Link, the stream with nothing playing went from the
    room's sound (-25 to -55 dBFS) to silence, and other programs' sound still came through.
  - **Transcribing it.** The stream goes through the same transcription pass and the same code as
    the mic. Both streams use the same quiet-speech lift, speaker-turn splits, speech cleanup,
    hotwords and speech gate, and their clips go through the same handlers (`Heard`,
    `NotSpeechHeard`). The stream has its own transcriber instance, so neither waits on the
    other's decode. It writes percepts with `source` `desktop`: `speech`, or `sound` for a clip
    that is not speech. Its voices are named by the same WhoSpoke rules (the far end of a call by
    name). The stream differs from the mic only where the source makes it differ:
    - It has its own voice continuity (a WhoSpoke instance of its own).
    - It is never answered (WhoSpoke's machine rule), and your voice in it does not count as you
      being in the room.

    Claude's own voice is named by the same rules as on the mic: its words (WhoSpoke's echo rule)
    and the speaking window. On the mic, that window is a guess from when the TTS played, 4 s
    plus the clip's length. Here it is known: the listener's own sound is recorded apart, so a
    clip is in the window when that sound played during it, counting the clip, the stream's pause
    and flush, and 2 s for its decode. A 1.5 s tail ("which is harmless"), written up 6 s after the
    voice stopped, fell outside the guessed window and came out `other`. So Claude's replies and
    spoken reports are kept as `desktop` percepts tagged `claude`, a clean copy of what it said,
    and their clips show up in VoiceLabeller marked `[desktop]`.
  - **Kept for labelling.** Every desktop clip is kept in `voice_clips` with `source` `desktop`
    and shows up in VoiceLabeller marked `[desktop]`. That covers the far end of a meeting, where
    the mic hears only your side, and clean speech and not-speech for the gate. Labelled desktop
    clips train the voice and gate layers the same way mic clips do, and `voice-check` replays
    them the way the daemon runs them.
  - **Not speech.** A clip the gate turns away, a clip with no words, noise text, or a clip the
    candidate tags not speech becomes a `sound` percept with `source` `desktop`, as on the mic. It
    counts as the room not being quiet, so held questions wait while music plays. The salience
    gate compares each stream's sounds with that stream's own, so a song between two coughs is
    not two scene changes.
  - **Mic echo.** Keep the mic's own audio enhancements on: they take the machine's sound out of
    what the mic hears. Whatever comes through anyway is dropped. A mic clip counts as the machine
    when it scores at least `DesktopEchoShare` (0.6) against what the machine said in the last
    30 s, on either of two measures (`EchoBook`):
    - **Word pairs:** the share of its word pairs the machine said. A person who reuses a few of
      its words still counts as a person.
    - **Words in order:** how well its words line up, in order, with one stretch of the machine's
      words, where each misheard, extra or missed word costs one. This counts only when at least
      four words match.
    - Why both: the mic's ASR of the speaker copy mishears words, and every wrong word breaks two
      pairs. "This is a desktop audio disk of a listener", heard for "...test of the listener",
      kept only 50% of its pairs, but its words line up at 78%.
    - On 240 copies of Claude's own voice that came through the mic, pairs alone caught 52% and
      either measure caught 62%. Among 123 of Damian's replies to what Claude had just said, no
      more were dropped than with pairs alone. The four-word floor keeps a reply like "why can't
      you use tools?" a person.

    The desktop stream writes its text up only once the machine pauses, or after 15 s of speech,
    so during a long speech the mic's copy of its start would come in first.
    - When the machine was playing during a mic clip, the desktop transcriber reads what it holds
      but hasn't written up (`Transcriber.PeekAsync`), and the clip is matched against that too.
    - The read is one decode, on the desktop stream's own speech model, at most 8 s. It is the
      only delay, and only clips heard while the machine plays have it.
    - On a 14.5 s spoken passage, the mic's copy of the first sentence was dropped after a 1.3 s
      read, 10 s before the desktop stream wrote the passage up.
    - Your own speech over the same passage was kept, about 1 s later than it would otherwise
      have been. The previous fixed wait held such clips for up to 5 s.
    - Claude's own voice needs no read-ahead: its words are known before it plays. While desktop
      audio is recording, a mic clip that repeats what Claude said in the last 30 s
      (`Responder.IsEcho`, the same `EchoBook` test) is dropped, logged as `Claude again, through
      the mic (..., by its words)`. So is a mic clip the voice rules name `claude` (voiceprint or
      speaking window), logged `by its voice`. The mic can mangle Claude's voice past any word
      test ("The adjanitis memory session festival bond" for "The AgenticMemory session finished
      making"), and the desktop copy is the record. A clip named as a person, like a barge-in,
      is kept. Only the other programs' part counts as the machine playing, so a reply or
      barge-in right after Claude speaks never waits for a read.
  - **Readers.** The voice brain and the noticer see these lines marked `(from the machine)`.
    Claude's own lines are not: the voice brain sees them marked `(you, aloud)`, and the noticer
    sees them tagged `[claude]`.
  - **Mute.** `MUTE` silences this stream too.
  - **Testing.** `Listener.exe desktop-test [seconds] [--play <wav>]` shows which loopback the
    stream got, the level each second, and the other programs' level on its own. It saves what it
    recorded as a WAV. `--play` plays a file from the test's own process, as the daemon plays
    Claude's voice: it shows in the level but not in the other programs' level.
- The self-hearing protections (it leaves the mic open while speaking, for barge-in) are not
  settings: while its TTS plays plus a 4 s echo tail (counted from when the speech was heard, not
  from when its transcription finished), anything scoring close to its own voiceprint is tagged
  `claude` and never answered -- and so is anything that mostly repeats what it said aloud in the
  last 30 s, whatever the voiceprint says. "Mostly repeats" is the Mic echo test above, through the
  same `EchoBook`: 60% of its word pairs, or of its words lined up in order with four or more
  matched. On the log's replies within 30 s, this caught 63% of the mic copies (pairs alone: 52%).
  The one more clip tagged `damian` it dropped was Claude's own "On it, I'll have the task look
  into..." heard back seven seconds later. While desktop audio is recording, the mic's copy is
  dropped instead of tagged, whether its words or its voice named it, since the desktop stream
  has the clean copy. VoiceLabeller then gets Claude's voice as `[desktop]` clips, not room copies.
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

## Session reports: your Claude Code sessions, said aloud

When a Claude Code session you are running stops, the listener says so at the next quiet moment:
what it finished, or what it needs from you. When it needs an answer, you can give it out loud.

- **What is reported.** `install.ps1` wires three hooks into `settings.json` once `Listener.exe` is
  built. They all run `Listener.exe session-hook stop|choice|permission`.
  - **Stop** (in the background, `asyncRewake`) fires when a turn of `SessionReportMinTurnSeconds`
    (60 s) or more ends. Quicker back-and-forth is being read on the screen anyway. The report says
    what was done and what is left. If the session asked you something, it ends with that question
    and waits for your answer. The question can be the desktop app's next-step question with its
    buttons, or a question at the end of its last message.
  - **AskUserQuestion** (PreToolUse) fires when the session asks you to choose. The question stays
    off the screen while the listener reads it out, and it goes ahead of any other report. The
    listener must start saying it within 20 s, or the app shows it as usual. That also happens when
    you are in a conversation with the listener or Do Not Disturb is on.
  - **Permission prompts** (Notification) are announced with what the session wants to do, and
    that it waits for you on the screen. Nothing said aloud answers one: you answer it in the app
    or the terminal.
- **How it is said.** A small narrator brain (`SessionNarratorModel`, haiku) turns the session's
  last message into at most three short sentences and names the session by its folder. It waits for
  a quiet moment: 10 s with no speech, the listener not talking and not in a conversation, and Do
  Not Disturb off. Only one report is said at a time.
  - A newer report from the same session replaces one still waiting.
  - A report not said within `SessionReportStaleMinutes` (60) is dropped.
  - A report is also dropped once you have typed into that session.
- **Answering.** When a report ends in a question, your reply goes to the session word for word. The
  session is told it came through speech-to-text, so a word may be misheard. The window for a reply
  is the usual conversation window (`ConversationSeconds`) plus 90 s.
  - For a Stop report from a session in the desktop app, your answer is typed into that session
    and sent, as your own message (prefixed "(by voice)"). If typing fails, or the session is a
    terminal one, the waiting hook exits with code 2 instead, which wakes the idle session with your
    answer as a system reminder.
  - For a choice, your answer becomes the question's answer and the session carries on.
  - The voice brain only acknowledges the answer. It does not hand it on itself (no `[NEW]` or
    `[TELL]`), so the work is not done twice.
  - If you type into the session before answering, the waiting report is withdrawn.
- **Which sessions are reported.**
  - Only sessions you are attending: the desktop app and interactive terminals
    (`CLAUDE_CODE_SESSION_ATTENDED=1`).
  - Unattended `claude -p` runs are silent: the voice brain, the noticer, the narrator,
    consolidation and reflection.
  - A `-p` run that should be reported sets `CLAUDE_LISTENER_ANNOUNCE=1`, as the EmailTodo hand-off
    does. Such a run is reported, but it cannot take an answer: `-p` ends without processing the
    wake.
- **When nothing is said.**
  - With `"SessionReportsEnabled": false`, the hooks exit at once.
  - When the listener is not running, the hooks return at once and nothing waits.
- **Where reports are kept.** Each report, what was said and the answer are kept in the
  `session_reports` table of the memory database.

### Do Not Disturb

Press `DndHotkey` (`Ctrl+Alt+Shift+D`) before a meeting. The listener stops talking at once, even
mid-word, and says nothing until you press it again. A falling double beep means on, a rising one
means off.

What Do Not Disturb changes:
- The listener still hears and keeps everything; that part is what MUTE controls. It just does not
  answer, ask or report.
- A waiting choice goes straight to the screen.
- Other reports wait. Once you switch it off, they are said if they are still fresh.

The setting is a `DND` file in the listener folder, like `MUTE`. Creating or deleting that file
switches it too, and it survives a restart. If another program already holds the key combination,
the log says so. In that case, set another one in `DndHotkey`: Ctrl, Alt, Shift and Win plus any
key name from .NET's `Keys` list, such as `"Ctrl+Alt+F12"`.

## Watching it live

`watch-percepts.ps1` in the listener folder is a console view of what the listener hears. install.ps1
puts it there and makes a **Claude Listener Watch** shortcut in the Start menu and on the desktop.
- **What it shows.** Each new percept as it lands: `HEARD` lines (speech, with whose voice) and
  `SCENE` lines (sounds). Between them, in grey, are the listener's own log lines: voice scores,
  gate and not-speech calls, top sounds, timings, session reports.
- **Keys.** `M` toggles `MUTE`, `D` toggles `DND`, `Q` closes the view. The listener keeps running
  either way.
- **The log.** It is one file a month (`logs\listener_yyyyMM.log`). The view moves to the new month's
  file when it appears, so it can stay open across the 1st.

## Voice identification: clips and the labelling window

Stage 1 of teaching the listener whose voice is whose from your own corrections. Every speech percept's
clip, from the mic or from desktop audio (`voice_clips.source`), is now kept, as a 16 kHz mono 16-bit WAV, so raw audio does reach disk -- about 115 MB per hour
of speech, under `clips\yyyy-MM-dd\<percept id>.wav` beside the listener (`ClipFolder` to move it).
Each clip gets a row in `voice_clips` (heard text, duration), its home-built voiceprint in
`voice_prints` (below), and, before anyone labels it, a guess from each candidate in `voice_guesses`:

- `home-trained` -- one softmax layer over the home-built voiceprint (`VoiceHead.cs`), trained on
  every identified clip of a second or more, with each owner of 5+ clips a class (`Not speech` and
  `Other` included), all classes weighted equally. It retrains within a minute of the labels
  changing (in a few seconds), and then guesses every open clip that has no guess of its own yet.
  It names the voices;
- `live` -- what `percepts.speaker` actually got: `home-trained`'s tag after the self/echo/stick
  rules;
- `gate` -- the speech gate (`SpeechGate*`, above): `Speech` or `Not speech`, rated on just that.
  The clips it turned away are in the list too, with no text and no other guess but `home-trained` (on a second or more).

Until 2026-11-29 the listener also ran three candidates over WeSpeaker, a downloaded describer:
enrolled fingerprints (`voices\*.json`), running averages per voice (`voice_profiles`), and the
same softmax layer over WeSpeaker's print. The home-built describer beat all three, so they were
retired. Their old guesses stay in `voice_guesses` (models `wespeaker-*`), and WeSpeaker's print in
`voice_clips.voiceprint`, but the window neither shows nor rates them.

Clips under 1 s are kept with a home-built print for the gate, but get no voice guess. Each
candidate's trust rating is the
share right over the newest 200 labelled clips it guessed before they were labelled (every guess is
made before its label, so each is an honest test), with a 95% lower bound. `Other` and `Not
speech` count as one answer, "not a known voice"; `Split` and `Unclear` clips are not counted. A
random share of clips (`ClipScoreShare`, 1 in 10) are *score clips*, listed on their own in the
window. The rating lives in `voiceid\` (C++, plain C interface), statically linked into the
window (`voiceid.dll` exports it too).

Unidentified clips and their files go after `ClipRetentionDays` (30), longer than the percepts'
`RetentionDays`, since a clip is worth keeping until it is labelled. An identified clip whose text
was checked (not marked Words unclear) loses its audio `ClipCheckedAudioHours` (24) after it was
identified, once its prints are made. Its label, text and prints stay, so training is unchanged.
It can no longer be played, though, or printed by a retrained describer. A negative value keeps
the audio. Clips marked Words unclear keep their audio. `ClipsEnabled: false` turns the whole
store off.

**`bin\VoiceLabeller.exe`** lists the clips not yet identified, newest first, with the text and two
guesses, each beside its confidence in a column of its own. **Live Tag** is the speaker the listener
tagged the clip with as it heard it. Where it tagged no one, the `home-trained` guess stands in, in
brackets. That happens when the gate turned the clip away, the clip is a split part, or it was heard
before the candidate could name anyone. **Gate** is the speech gate's verdict. The live tag and the
`home-trained` guess agree wherever both exist, except where the live tag overrode the guess: under the
bar it says Other, and the listener's rules (Claude's own voice, a run of one speaker, self) can name
someone else. Click a header to sort on it: the confidences highest first, names A first, and again to
turn it round. Blanks always go last. Heard flips newest and oldest first. Nothing plays until you press **Play** (or `Ctrl+Space`; `Esc` stops). The owner
box offers the names already used and is prefilled from the label, else from what Live Tag shows. Correct the
text if speech-to-text got it wrong, then **Identified** (`Ctrl+Enter`); **Save** (`Ctrl+S`) keeps
the change but leaves the clip open. **Not speech** (`Ctrl+N`) marks clips with no voice in them
(music, TV, noise) as done: they teach the candidate and the gate what noise sounds like. **Unclear** (`Ctrl+U`) marks speech whose voice you cannot tell (too muddy, too far) as
done: it teaches nothing and is never rated, so muddy speech does not teach that voices are noise.
**Words unclear** (`Ctrl+W`) identifies the voice in the owner box but marks the words as not known
(`voice_unclear_text`): the clip teaches the voice candidates, and its text is never taken as
checked. Changing its text, or un-identifying it, takes the mark off. **Voice, no words** (`Ctrl+L`) is for a
person's sound with no words in it: a laugh, a cough, a cleared throat (`voice_no_words`). The owner is whoever made
it: the owner box if it names a voice, else the clip's own label or guess, else the most-labelled person (the status
line says when it fell back to that). The gate learns the clip as not speech, and the voice candidate leaves it out, so
it is taught neither as that person's speech nor as background noise. Identifying the clip any other way, or
un-identifying it, takes the mark off. The **Voice** and **Words** columns show what each identified clip is stored
as: a voice or not, and its words Clear, Unclear or None. Select a run (shift/ctrl-click, or From/To times such as
`21:10`) to identify several at once; with the owner box empty, each takes its own prefill. The
*Identified* view lets you relabel or un-identify; the candidates retrain from the stored prints
within a minute. The ratings line at the bottom shows each candidate's trust and count.

**Suggest cuts** asks the listener where the selected clip's voice changes and puts a cut at each place
(`Listener.exe suggest-cuts`: a one-second window slid along the clip, each named by the `home-trained` candidate, a
cut wherever the name changes). It takes under a second: the running listener keeps its trained candidate on disk (`clips\home-trained.head`,
rewritten each time the labels change), and the button reads that. With no such file, or one over a day old, it trains
the candidate from the labels first, which takes about ten seconds. The cuts
are a start to check by ear, not a verdict: against clips cut by hand it found 27 of 31 cuts within half a second when
the candidate knew both voices, with about one cut too many per clip. It cannot tell apart a voice it has never been
taught, and a turn under a second is too short to hear.

A clip with two people in it can be **split** by hand. The strip under the list shows the selected
clip's sound: click to set where Play starts, double-click to put a cut there (right-click a cut
to take it out), then **Split**. Each part becomes a clip of its own (`<clip>.p1.wav`, ... beside
the original, linked in `voice_splits`), with the original's text to trim and its own owner.
`Listener.exe clip-prints <db> <clip id> [...]` gives the parts their home-built prints (in about
half a second); the window runs it for you, and the daemon guesses them within a minute. The
original is then shown as owner `Split`: speech to the gate, never a voice class, never scored. Un-identifying it (from *All clips* or *Identified*) undoes the split: the parts, their
labels and their files are deleted, and the original is open again.

It
opens `--db <path>`, else `%CLAUDE_MEMORY_DB%`, else `Database` from `listener.json`, and is safe
to use while the daemon runs (busy timeout, short transactions).

Building: `voiceid\build.ps1 -OutDir C:\Tools\listener\bin -Test` needs Visual Studio or the Build
Tools with the "Desktop development with C++" workload; install.ps1 runs it after the dotnet
publish and warns (the listener still runs, but names no voices) when the tools are missing.

`Listener.exe replay [--desktop] [--machine <wav>] <wav> [...]` feeds recorded 16 kHz mono WAVs
through the live path at real time, as the mic (or, with `--desktop`, as desktop audio). With
`--machine`, that file plays as desktop audio from the same moment, on its own transcriber, as the
live capture feeds it. Use it to test the mic's copy of what the machine plays. It writes real percepts and clips
to the configured `Database`, and the responder and noticer act on them as usual (the responder may
drive the desktop app), so run it from a copy of the listener folder whose `listener.json` points
at a database copy with those switched off. The copy's clip paths still point at the real clips
folder, and startup deletes the audio of labelled clips that are past `ClipCheckedAudioHours`. So
clear them first (`UPDATE voice_clips SET wav_path = NULL`).

### Checking a change: voice-check

`Listener.exe voice-check <db> [--save <file>] [--against <file>]` replays your labelled clips
through the speech gate, the noise-text filter and `WhoSpoke`: the same code the daemon runs. Then
it prints how often each step was right. Some of the numbers:
- speech the gate turned away, and noise it let through;
- voices named right, or given someone else's name;
- your clips named you, and other clips named you;
- what may be answered;
- how often the stick carried the right name.

Each day is held out in turn. The candidate and the gate are trained on the other days' labels,
and that day's clips are replayed in the order they were heard. It reads only the stored prints and
text, never audio, and writes nothing, so it runs on a copy alongside the daemon. On one machine it
took about 12 s for 6,300 clips.

Training is deterministic, so the same database always gives the same numbers. To judge a change,
run the installed `Listener.exe` with `--save` and the new build with `--against` on the same
database copy. Every line shows its change, any that got worse is marked `WORSE`, and the exit
code is 1. The speaking-window rules need to know what Claude's voice was doing when a clip was
heard. Clips record that in `voice_clips.claude_quiet_s` and `claude_echo` from 2026-11-29 on;
older clips are replayed as if Claude was silent, and those labelled Claude are left out of the
score.

All the defaults here (the 1-in-10 share, the 200-clip window) are provisional, to be settled by
measurement on real voices.

## The home-built describer

A describer turns a clip into a 256-number voiceprint. The listener first used WeSpeaker (through
sherpa-onnx), trained by someone else on other people's audio. `describer\` is its home-built
replacement, written from scratch with no dependency beyond Windows and, for training on the
graphics card, the CUDA toolkit. It is trained on the graphics card and runs on the NPU. It joined
the listener as one more candidate, `home-trained`, earned the naming of voices (on one machine's
afternoon game audio it got 26 of 28 clips where WeSpeaker's got 9), and replaced WeSpeaker
entirely on 2026-11-29.

In the listener:

- `describer.dll` (built by `describer\build.ps1 -DllOnly`, needs nothing but Windows and an AVX2
  processor) sits in `bin\`. `HomeDescriber` in `listener.json` names the model under `models\`
  (default `describer.model`); with no model there, no voice is named and the gate is off.
- `describer\describer.model` (17 MB, tag `home-459c1cd1f696`) is the trained model, and
  `install.ps1` puts it in `models\`. It was trained on LibriSpeech's 960 hours (2,338 readers),
  with one machine's room noise mixed under the speech. LibriSpeech is by Panayotov, Chen, Povey
  and Khudanpur (ICASSP 2015), from LibriVox audiobooks, under CC BY 4.0
  ([openslr.org/12](https://www.openslr.org/12)). The model holds weights only, no audio.
- It runs on the NPU when the machine has one that takes it (`HomeDescriberOnNpu`, on by
  default; the log's "home-built describer" line says where it runs), else on one CPU core.
- Each clip gets a home-built print in `voice_prints` (clip, model tag, print). Clips under a second get one too, down to 0.2 s, but only the speech gate uses those.
  Voices are told apart on a second or more. The tag is `home-` and the start of the model file's
  SHA-256, so a retrained model never mixes with an old one's prints. NPU and CPU prints agree to
  a cosine of 0.99999, so they share the tag.
- In the background the daemon gives earlier clips their prints from their WAVs (newest first, up
  to 50 s a minute), then trains `home-trained` and the gate on them.
- Clips heard before it was installed are already labelled, so their guesses would not be honest
  tests: its rating builds from the clips you label after.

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

## Driving the Claude desktop app

The listener directs your Claude Code sessions through the Claude desktop app's own window, with
Windows UI Automation (`DesktopDriver.cs`). Hooks cannot do this: a message handed back through a
hook arrives as an automated event, not as your turn. What the listener types arrives as your own
message, and a session it starts is started as if you pressed New. It never presses a permission
card: those are announced, and you answer them on the screen.

- **Starting a session.** Ask for real work ("Claude, start a session in AgenticMemory to fix the
  hotkey"). The voice brain answers with a `[NEW] <folder> | <first message>` line; the listener
  presses New, picks the folder in the app's folder search, and sends the message. The folder must
  be among the app's recent folders. The session starts only if the New page shows
  `Permissions: Auto`: the listener never changes a permission mode, so a folder the app remembers
  in another mode is left for you to set. A "Trust this workspace?" dialog is cancelled, never
  accepted. Folder links (`claude://code/new?folder=`) are not used, because they always raise it.
- **Talking to a session.** "Tell the WebShop session to run the tests" becomes `[TELL] <title> |
  <message>`, typed into that session and sent. The voice brain is told your recent sessions by
  title and the folders you work in, again only when the list changes. Nothing is typed over a
  draft in the session's box, or into a session waiting on a permission.
- **The window.** There is one app window, so each action brings the session it acts on to the
  front. Every press is made by the control's exact role and name, after checking that the page is
  still the right session (or the New page).
- **Trying it by hand.** `Listener.exe desktop sessions | card <session> | send <session> <text> |
  new <folder> <text>` does what the daemon does by voice. `<session>` is the app's id
  (`local_...`) or a Claude Code session id. `card` only reads what a waiting permission asks.
- **Off.** `"DesktopControlEnabled": false` turns it all off: spoken work requests are declined,
  and answers go back through the hook.

### Tools only your machine has

The source names only the tools every install has (the memory database and its skills). Anything
else you want the voice brain to reach for -- a script over your own task list, a
skill for one of your apps -- goes in `listener.json`, so it never ships to anyone without it:

- **`ResponderTools`** -- a paragraph added to the voice brain's instructions: what quick read-only
  lookup it can make and the exact command. For example: `For my task list (what's overdue, due
  today), run: python -I "C:\path\to\todo.py" list`.
It is empty by default, and a change takes effect when the daemon restarts. Commands the voice
brain runs still need a matching allow rule in `voice-settings.json`.
