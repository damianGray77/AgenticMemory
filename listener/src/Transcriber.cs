using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using SherpaOnnx;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace Listener;

/// <summary>
/// Turns speech into text as it's heard. Audio goes in as it arrives (16 kHz mono, from the microphone or, for testing,
/// a file), and text comes out a stretch at a time, each time a few seconds of speech has ended in a pause. Silero VAD
/// finds the speech, so silence never reaches Whisper, and an optional speech gate behind it turns away what the VAD
/// let through that is not speech after all (music, the TV, a game). The speech is kept in memory, never on disk, so that once
/// recording stops it can be gone over again with a better model (<see cref="CleanUpAsync"/>).
/// </summary>
public sealed class Transcriber
{
    public const int SampleRate = 16000;
    /// <summary>The Whisper model in <see cref="AppPaths.ModelsDirectory"/> used unless another is picked.</summary>
    public const string DefaultModel = "ggml-large-v3-turbo-q5_0.bin";
    /// <summary>
    /// The model a recording is cleaned up with unless another is picked: the same as live, going over the whole recording
    /// with a wider search. On a 15-minute test, large-v3 took three times as long and dropped two of eight turns.
    /// </summary>
    public const string CleanUpModel = DefaultModel;
    /// <summary>The Silero VAD model in <see cref="AppPaths.ModelsDirectory"/> that finds the speech.</summary>
    public const string VadModel = "ggml-silero-v6.2.0.bin";

    // Between the pieces of speech in a stretch, in place of the silence taken out.
    const int GapSamples = SampleRate / 5;
    // Whisper's word timings run early: a new speaker's first word kept going to whoever spoke before (14 of 33 turns in a
    // 15-minute test). Taken this much later, 3 of 33 did; 0.4 seconds did about as well, 0.6 as badly as none.
    const double WordLag = 0.2;
    // A speaker who never pauses is split into pieces no longer than this.
    static readonly TimeSpan LongestSpeech = TimeSpan.FromSeconds(30);
    // Lifting quiet speech: measured 20 ms at a time, raised toward this level (RMS) but by no more than MaxGain, and
    // the level heard falls to about a third in a second once it goes quiet.
    const int FrameSamples = SampleRate / 50;
    public const float TargetLevel = 0.1f;
    public const float MaxGain = 10;
    const float LevelFall = 0.98f;

    readonly Channel<float[]> _audio = Channel.CreateUnbounded<float[]>(new UnboundedChannelOptions { SingleReader = true });
    readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Task<float[]> _work;

    /// <summary>Loads the models and starts listening for audio, on a background task.</summary>
    /// <param name="prompt">Names and words to expect (people, projects, jargon), so Whisper spells them right. May be empty.</param>
    /// <param name="onText">Each stretch of text with its speech audio (for speaker ID), in order, as it's ready. Called on a background thread.</param>
    /// <param name="stretchSeconds">
    /// How much speech builds up before it's written up. Whisper reads 30 seconds at a time however little it's given, so
    /// shorter stretches show text sooner but cost more: about a second each on a GPU, half a minute on a CPU.
    /// </param>
    /// <param name="pauseSeconds">How long speech has to stop for before a stretch can end there without cutting off a word.</param>
    /// <param name="liftQuietSpeech">Raise quiet speech (a speakerphone across the room) toward the level of speech at the mic.</param>
    /// <param name="flushSeconds">
    /// Ambient use: speech waiting to be transcribed is written up once this long passes with no new speech,
    /// instead of waiting for a full stretch to build (sparse speech would otherwise sit for hours). 0 = off.
    /// </param>
    /// <param name="splitTurns">
    /// Diarization-lite: given a stretch and its VAD pieces (start/end sample offsets), returns the sample offsets at
    /// which a different VOICE takes over -- empty for one voice. The stretch is then transcribed and emitted as one
    /// piece per voice turn, so a fast back-and-forth (replies quicker than the pause threshold) isn't glued into one
    /// utterance under one name. Null = off.
    /// </param>
    /// <param name="cleaner">
    /// Speech-only cleanup: each clip is denoised right before the speech model reads it. onText still gets the clip as
    /// heard (speaker ID learns from uncleaned audio), and nothing upstream changes. Null = off.
    /// </param>
    /// <param name="hotwords">
    /// Words (or phrases) the Parakeet decoder is biased toward while it decodes -- not a find-and-replace on its
    /// output. Null or empty = plain greedy decoding. Whisper ignores these; it has the prompt.
    /// </param>
    /// <param name="hotwordScore">The bonus for each word piece of a hotword a decoding path follows.</param>
    /// <param name="notSpeech">
    /// The speech gate, behind the VAD: true when a clip the VAD let through is not speech after all (music, the TV, a
    /// game, the room). Such a clip goes to onNotSpeech instead of onText, with the speech model's text of it (for labelling
    /// only; the listener hears it as a sound). Never read ahead. Asked again as
    /// the stretch grows, so it should be cheap. Null = off: everything the VAD finds is transcribed.
    /// </param>
    /// <param name="onNotSpeech">Each clip the gate turned away and its text (empty when none), and each clip the speech model
    /// found no words in, in order with onText's. Called on a background thread.</param>
    /// <param name="vadThreshold">
    /// Silero's speech probability at or above which a moment is speech (its own default is 0.5). Lower hears quiet and
    /// far-off speech that would be missed; with the gate behind it, the noise that also lets in is turned away there.
    /// </param>
    public Transcriber(string modelPath, string vadModelPath, string prompt, Action<string, float[]> onText, Action<string>? log,
        double stretchSeconds, double pauseSeconds, bool liftQuietSpeech, bool keepSpeech = true, double flushSeconds = 0,
        Func<float[], IReadOnlyList<(int Start, int End)>, int[]>? splitTurns = null, SpeechCleaner? cleaner = null,
        IReadOnlyList<string>? hotwords = null, float hotwordScore = 1f, CancellationToken ct = default,
        Func<float[], bool>? notSpeech = null, Action<string, float[]>? onNotSpeech = null, float vadThreshold = 0.5f)
    {
        foreach (var path in new[] { modelPath, vadModelPath })
            if (!File.Exists(path) && !Directory.Exists(path)) throw new FileNotFoundException($"The speech model \"{path}\" isn't there.", path);
        var hot = hotwords?.Select(w => w.Trim()).Where(w => w.Length > 0).ToArray() ?? [];
        _work = Task.Run(() => RunAsync(modelPath, vadModelPath, prompt.Trim(), onText, log, stretchSeconds, pauseSeconds, liftQuietSpeech, keepSpeech, flushSeconds, splitTurns, cleaner, hot, hotwordScore,
            notSpeech, onNotSpeech, vadThreshold, ct), ct);
    }

    /// <summary>
    /// Completes once the models have loaded, or throws why they couldn't. Audio added before then waits, so recording can
    /// start straight away; this says whether it'll be heard.
    /// </summary>
    public Task Ready => Task.WhenAny(_loaded.Task, _work).Unwrap();

    /// <summary>Adds audio that was just heard: 16 kHz mono samples. Returns at once. The array is kept, so don't change it after.</summary>
    public void Add(float[] samples) => _audio.Writer.TryWrite(samples);

    readonly ConcurrentQueue<(double Seconds, TaskCompletionSource<string> Answer)> _peeks = new();

    /// <summary>
    /// What the speech model makes of the speech heard but not yet written up: the stretch waiting for its pause and
    /// flush, and any speech still going on, at most its last <paramref name="seconds"/>. For telling whether a clip from
    /// another stream repeats this one before this one writes it up (a long speech is written up only when it pauses).
    /// Nothing is emitted and nothing else changes. Answered at the next block of audio, after any write-up in progress;
    /// empty when nothing is waiting. One decode, on this instance's speech model.
    /// </summary>
    public Task<string> PeekAsync(double seconds)
    {
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _peeks.Enqueue((seconds, answer));
        return answer.Task;
    }

    /// <summary>
    /// Says there's no more audio and waits for the rest to be transcribed. Returns all the speech heard, with the silence
    /// taken out, for <see cref="CleanUpAsync"/>. Throws whatever stopped the work, like a model that wouldn't load, or
    /// <see cref="OperationCanceledException"/> if it was cancelled.
    /// </summary>
    public async Task<float[]> CompleteAsync()
    {
        _audio.Writer.TryComplete();
        return await _work;
    }

    // (EmailTodo's CleanUpAsync re-pass is not carried over: an always-on listener keeps no
    // recording to clean up, which is also why keepSpeech is false here.)

    /// <summary>
    /// Lifts quiet speech in place, one block of 16 kHz samples after another: the gain follows the level of the last
    /// moment, dropping at once when it gets loud and rising over a second or two when it goes quiet, up to MaxGain.
    /// Loud speech is left as it is. Start with level = <see cref="TargetLevel"/> and gain = 1, and pass the same two on.
    /// </summary>
    public static void LiftQuietSpeech(float[] block, ref float level, ref float gain)
    {
        for (var from = 0; from < block.Length; from += FrameSamples)
        {
            var frame = block.AsSpan(from, Math.Min(FrameSamples, block.Length - from));
            var sum = 0f;
            foreach (var sample in frame) sum += sample * sample;
            // (The microphone's packets are 10 ms, so a frame can be shorter than FrameSamples.)
            level = Math.Max(MathF.Sqrt(sum / frame.Length), level * MathF.Pow(LevelFall, frame.Length / (float)FrameSamples));
            var next = Math.Clamp(TargetLevel / level, 1, MaxGain);
            for (var i = 0; i < frame.Length; i++)
                frame[i] = Math.Clamp(frame[i] * (gain + (next - gain) * i / frame.Length), -1, 1);
            gain = next;
        }
    }

    async Task<float[]> RunAsync(string modelPath, string vadModelPath, string prompt, Action<string, float[]> onText, Action<string>? log,
        double stretchSeconds, double pauseSeconds, bool liftQuietSpeech, bool keepSpeech, double flushSeconds,
        Func<float[], IReadOnlyList<(int Start, int End)>, int[]>? splitTurns, SpeechCleaner? cleaner, string[] hotwords,
        float hotwordScore, Func<float[], bool>? notSpeech, Action<string, float[]>? onNotSpeech, float vadThreshold, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        // Two speech engines behind one recognize() seam. A DIRECTORY is a sherpa-onnx NeMo
        // transducer (Parakeet TDT: encoder/decoder/joiner + tokens) -- a transducer can only emit
        // tokens aligned to actual audio frames, so the Whisper failure class (invented "Thank you."s,
        // repetition loops on junk) is impossible by construction. A .bin FILE is a Whisper GGML model.
        using var whisperFactory = Directory.Exists(modelPath) ? null : WhisperFactory.FromPath(modelPath);
        // TemperatureInc 0 disables whisper.cpp's fallback ladder (retry a failed window at ever
        // higher temperatures, up to 5 extra decodes). An ambient mic feeds plenty of junk -- music,
        // rumble, far-off TV -- and junk fails the quality checks EVERY time, so the ladder turns a
        // 2s stretch into a 25s decode just to produce a hallucination the filter drops anyway.
        // Real speech passes on the first try; hard audio gets one honest attempt.
        await using var whisper = whisperFactory == null ? null : BuildWhisper();
        using var parakeet = whisperFactory != null ? null : BuildParakeet();
        // Both engines read the clip through the cleaner when there is one: speech-only cleanup, the one
        // place it can go without touching what the sound tagger or speaker ID hear.
        Func<float[], Task<string>> decode = whisper != null
            ? async audio =>
            {
                var text = new StringBuilder();
                await foreach (var segment in whisper.ProcessAsync(cleaner?.Clean(audio) ?? audio, ct)) text.Append(segment.Text);
                return text.ToString();
            }
            : audio => Task.Run(() =>
            {
                using var stream = parakeet!.CreateStream();
                stream.AcceptWaveform(SampleRate, cleaner?.Clean(audio) ?? audio);
                parakeet.Decode(stream);
                return stream.Result.Text;
            }, ct);
        // One decode at a time: eager passes and write-ups already take turns, and a peek (PeekAsync) waits its turn too.
        var decoding = new SemaphoreSlim(1, 1);
        Func<float[], Task<string>> recognize = async audio =>
        {
            await decoding.WaitAsync(ct);
            try { return await decode(audio); }
            finally { decoding.Release(); }
        };
        using var vadFactory = WhisperVadFactory.FromPath(vadModelPath);
        using var vad = vadFactory.CreateBuilder().WithMaxSpeechDuration(LongestSpeech).WithThreshold(vadThreshold).Build();
        log?.Invoke(whisper != null
            ? $"Loaded {Path.GetFileName(modelPath)} on {RuntimeOptions.LoadedLibrary} in {clock.Elapsed.TotalSeconds:0.0}s"
            : $"Loaded {Path.GetFileName(modelPath)} (NeMo transducer, no hallucination by construction" +
              (hotwords.Length > 0 ? $"; beam search biased toward {string.Join(", ", hotwords)} at {hotwordScore:0.##}" : "") +
              $") in {clock.Elapsed.TotalSeconds:0.0}s");
        if (whisper != null && hotwords.Length > 0) log?.Invoke("Hotwords apply to Parakeet only; Whisper spells names from Prompt.");
        _loaded.SetResult();

        WhisperProcessor BuildWhisper()
        {
            var builder = whisperFactory!.CreateBuilder().WithLanguage("en").WithTemperatureInc(0);
            if (prompt.Length > 0) builder = builder.WithPrompt(prompt);   // (Parakeet has no prompt: proper nouns ride on its own vocabulary)
            return builder.Build();
        }

        OfflineRecognizer BuildParakeet()
        {
            var config = new OfflineRecognizerConfig();
            config.ModelConfig.Transducer.Encoder = Path.Combine(modelPath, "encoder.int8.onnx");
            config.ModelConfig.Transducer.Decoder = Path.Combine(modelPath, "decoder.int8.onnx");
            config.ModelConfig.Transducer.Joiner = Path.Combine(modelPath, "joiner.int8.onnx");
            config.ModelConfig.Tokens = Path.Combine(modelPath, "tokens.txt");
            config.ModelConfig.ModelType = "nemo_transducer";
            config.ModelConfig.NumThreads = 2;   // same restraint as the other ONNX sessions: the ears must stay cheap
            config.ModelConfig.Provider = "cpu";
            config.DecodingMethod = "greedy_search";
            if (hotwords.Length == 0) return new OfflineRecognizer(config);
            // Hotwords bias the decoding itself; nothing rewrites the text afterwards. Beam search keeps a
            // few candidate readings alive and gives a reading a bonus for each word piece it follows of a
            // hotword (taken back if it leaves the word partway), so a close call between "Claude" and
            // "Floyd" tips toward Claude while clear speech still decides. sherpa-onnx spells each hotword
            // with a sentencepiece vocabulary, which the Parakeet export doesn't ship: tokens.txt stands in,
            // every piece at the same cost, so the fewest-piece spelling wins -- the one the model itself
            // emits ("Claude" = _C l a ud e). Both files are read at construction, then deleted.
            var vocab = Path.Combine(Path.GetTempPath(), $"listener-{Environment.ProcessId}-{Guid.NewGuid():N}.vocab");
            var list = Path.ChangeExtension(vocab, ".hotwords");
            try
            {
                File.WriteAllLines(vocab, File.ReadLines(config.ModelConfig.Tokens)
                    .Select(line => line.LastIndexOf(' ') is var cut and > 0 ? line[..cut] : "")
                    .Where(piece => piece.Length > 0 && piece is not ("<unk>" or "<blk>"))
                    .Select(piece => piece + "\t-1"));
                File.WriteAllLines(list, hotwords);
                config.DecodingMethod = "modified_beam_search";
                config.MaxActivePaths = 4;
                config.HotwordsFile = list;
                config.HotwordsScore = hotwordScore;
                config.ModelConfig.ModelingUnit = "bpe";
                config.ModelConfig.BpeVocab = vocab;
                return new OfflineRecognizer(config);
            }
            finally
            {
                File.Delete(vocab);
                File.Delete(list);
            }
        }

        // Heard but not yet in a stretch: speech still going on, or the last moment of quiet.
        var pending = new List<float>();
        // Speech that has ended, waiting to be transcribed.
        var stretch = new List<float>();
        // Where each VAD piece sits inside the stretch -- the only places a turn change can hide.
        var pieces = new List<(int Start, int End)>();
        // The stretches transcribed so far, for the clean-up.
        var stretches = new List<float[]>();
        // How much of pending the VAD has looked at, and how much more to hear before it looks again: a second, or less
        // when the pause or the flush runs out sooner. Looking once a second left the decision that the speaker was done
        // up to two seconds late (a second at the pause, another at the flush), about one on average, on top of the
        // wait they already take; now it looks when they run out, and never more often than before while speech goes on.
        var looked = 0;
        var lookIn = SampleRate;
        var level = TargetLevel;
        var gain = 1f;
        // When the speech in the stretch last ended (on the clock): the flush counts from there, not from when the pause
        // was noticed. Counted from the noticing, the two ran one after the other, 1.4 s and then 2 s, so an answer
        // waited 3.4 s after the speaker stopped; counted from the end of the speech they overlap, and it waits the
        // longer of the two (2 s), which is also how long a speaker can stop mid-sentence and still be one percept.
        var speechEndedAt = TimeSpan.Zero;
        // Eager transcription: the stretch is parsed WHILE the flush clock decides whether the
        // speaker is done, so the finalized text is ready the moment the utterance is declared
        // over, instead of only starting then. Whisper runs are serialized: a new eager pass only
        // starts once the previous finished, and the emit path awaits any in-flight pass.
        Task<string>? eager = null;
        float[]? eagerAudio = null;
        // The gate's last answer, for the stretch as long as it was then: the stretch only grows until it is
        // transcribed, so the same length is the same audio, and the eager check is not paid for twice.
        var gatedLength = -1;
        var gatedNoise = false;
        bool IsNoise(float[] audio)
        {
            if (audio.Length == gatedLength) return gatedNoise;
            gatedNoise = AskGate(audio);
            gatedLength = audio.Length;
            return gatedNoise;
        }
        // A clip the gate turned away is read all the same, for its label only: a failure costs the text, not the clip.
        async Task<string> ReadNoise(float[] audio)
        {
            if (onNotSpeech == null) return "";
            try { return (await recognize(audio)).Trim(); }
            catch (Exception ex) { log?.Invoke($"Reading a not-speech clip failed: {ex.Message}"); return ""; }
        }
        bool AskGate(float[] audio)
        {
            if (notSpeech == null) return false;
            try { return notSpeech(audio); }
            catch (Exception ex) { log?.Invoke($"Speech gate failed: {ex.Message}"); return false; }
        }

        await foreach (var block in _audio.Reader.ReadAllAsync(ct))
        {
            // The gain follows the level of the last moment: it drops at once when it gets loud and rises over a second
            // or two when it goes quiet. Loud speech is left as it is.
            if (liftQuietSpeech) LiftQuietSpeech(block, ref level, ref gain);
            pending.AddRange(block);
            while (_peeks.TryDequeue(out var peek)) Peek(peek.Seconds, peek.Answer);
            if (pending.Count - looked < lookIn) continue;
            var had = stretch.Count;
            var speechGoing = TakeSpeech(all: false, out var pauseEndsIn, out var quietFor);
            looked = pending.Count;
            if (stretch.Count > had) speechEndedAt = clock.Elapsed - TimeSpan.FromSeconds(quietFor);
            // Next look: when the speech going on would have paused long enough to end its piece, or when the flush
            // would fire, if either comes within the second (a hair after, so the check is past its threshold).
            var nextLook = 1.0;
            if (speechGoing) nextLook = pauseEndsIn + 0.03;
            else if (flushSeconds > 0 && stretch.Count > 0) nextLook = flushSeconds - (clock.Elapsed - speechEndedAt).TotalSeconds + 0.03;
            lookIn = (int)(Math.Clamp(nextLook, 0.1, 1.0) * SampleRate);
            // Eager passes only run while WAITING for the speaker to be declared done -- never while
            // speech is still coming in. During a continuous conversation each pass would re-parse the
            // whole growing stretch just to be superseded: measured 4+ cores saturated and real runs
            // queuing up to 55s behind the churn. Idle-wait parsing is the whole eager idea anyway.
            if (!speechGoing && stretch.Count > 0 && (eager == null || eager.IsCompleted) && eagerAudio?.Length != stretch.Count)
            {
                eagerAudio = stretch.ToArray();
                // Noise is not read ahead: the gate turns it away when the stretch ends, unless it grows into speech.
                eager = IsNoise(eagerAudio) ? null : recognize(eagerAudio);
            }
            // The idle flush waits while speech is going on again: a speaker who stops to collect their
            // thoughts and carries on is still mid-utterance, and flushing then cut one sentence into two
            // percepts (the second often judged not-for-Claude and dropped). The stretch cap still bounds it.
            if (stretch.Count >= stretchSeconds * SampleRate ||
                (flushSeconds > 0 && !speechGoing && stretch.Count > 0 && (clock.Elapsed - speechEndedAt).TotalSeconds > flushSeconds))
                await TranscribeAsync();
        }
        TakeSpeech(all: true, out _, out _);
        if (stretch.Count > 0) await TranscribeAsync();
        while (_peeks.TryDequeue(out var late)) late.Answer.TrySetResult("");   // all written up: nothing waits

        // All of it in one piece, the stretches apart as their pieces are.
        var whole = new float[stretches.Sum(s => s.Length) + Math.Max(0, stretches.Count - 1) * GapSamples];
        var at = 0;
        foreach (var piece in stretches)
        {
            piece.CopyTo(whole, at);
            at += piece.Length + GapSamples;
        }
        return whole;

        // A peek (PeekAsync): the newest audio waiting to be written up -- the end of the stretch, then pending (speech
        // still going on, and the last moments) -- read on the side. The audio loop goes on meanwhile.
        void Peek(double seconds, TaskCompletionSource<string> answer)
        {
            var take = Math.Min(stretch.Count + pending.Count, (int)(seconds * SampleRate));
            if (take < SampleRate / 4) { answer.TrySetResult(""); return; }
            var audio = new float[take];
            var fromPending = Math.Min(take, pending.Count);
            var fromStretch = take - fromPending;
            stretch.CopyTo(stretch.Count - fromStretch, audio, 0, fromStretch);
            pending.CopyTo(pending.Count - fromPending, audio, fromStretch, fromPending);
            _ = Task.Run(async () =>
            {
                try { answer.TrySetResult((await recognize(audio)).Trim()); }
                catch (Exception ex) { answer.TrySetException(ex); }
            });
        }

        // Moves speech from pending to the stretch: the speech that has ended, or at the end, all of it.
        // Returns whether someone is still mid-speech (the VAD sees speech running into the lookahead), and then
        // pauseEndsIn: how many seconds more of quiet would end that speech's piece. quietFor: how long ago the last
        // piece it moved into the stretch ended.
        bool TakeSpeech(bool all, out double pauseEndsIn, out double quietFor)
        {
            var heard = pending.Count / (double)SampleRate;
            var taken = 0;
            int? going = null;
            pauseEndsIn = 0;
            quietFor = 0;
            foreach (var speech in vad.DetectSpeech(CollectionsMarshal.AsSpan(pending)))
            {
                // Pre-roll: the VAD latches onto speech a beat late on a far-field mic, clipping the
                // first word's head -- a one-syllable wake word ("Claude") can vanish entirely. Reach
                // back 0.4s before the detected onset; the buffer keeps a trailing second for exactly this.
                var start = Math.Clamp((int)(speech.Start.TotalSeconds * SampleRate) - (SampleRate * 2 / 5), taken, pending.Count);
                if (!all && speech.End.TotalSeconds > heard - pauseSeconds)
                {
                    going ??= start;
                    pauseEndsIn = speech.End.TotalSeconds + pauseSeconds - heard;   // the last piece's end decides
                    continue;
                }
                if (going != null) continue;
                var end = Math.Clamp((int)(speech.End.TotalSeconds * SampleRate), start, pending.Count);
                if (stretch.Count > 0) stretch.AddRange(new float[GapSamples]);
                var pieceStart = stretch.Count;
                stretch.AddRange(CollectionsMarshal.AsSpan(pending)[start..end]);
                pieces.Add((pieceStart, stretch.Count));
                taken = end;
                quietFor = Math.Max(0, heard - speech.End.TotalSeconds);
            }
            // What's before speech still going on is done with. With none going on, the last second is kept in case some is starting.
            pending.RemoveRange(0, going ?? Math.Max(taken, pending.Count - SampleRate));
            return going != null;
        }

        async Task TranscribeAsync()
        {
            var started = clock.Elapsed;
            // The eager copy when it is the whole stretch: the same samples, and the gate's print of it is reused.
            var audio = eagerAudio?.Length == stretch.Count ? eagerAudio : stretch.ToArray();
            var turns = pieces.ToArray();
            pieces.Clear();
            // An always-on listener (keepSpeech false) never cleans up afterward, so keeping
            // every stretch would grow without bound; a bounded recording keeps them for CleanUpAsync.
            if (keepSpeech) stretches.Add(audio);
            stretch.Clear();
            var noise = IsNoise(audio);
            gatedLength = -1;   // the next stretch starts afresh
            // Diarization-lite: a voice change inside the stretch means two turns got glued together
            // (the reply came quicker than the pause threshold). Cut at the changes and transcribe
            // each voice's run separately, so each percept carries one voice and one name.
            var cuts = Array.Empty<int>();
            if (noise)
            {
                // The gate turned the whole stretch away: not split, but still read, so a wrong call can be put right
                // when it is labelled (the listener hears it as the sound it is, not as these words).
                if (eager != null) try { await eager; } catch { /* superseded */ }
                eager = null;
                eagerAudio = null;
                onNotSpeech?.Invoke(await ReadNoise(audio), audio);
                return;
            }
            if (splitTurns != null && turns.Length > 1)
                try { cuts = splitTurns(audio, turns); }
                catch (Exception ex) { log?.Invoke($"Turn split failed: {ex.Message}"); }
            if (cuts.Length > 0)
            {
                // The eager pass parsed the glued stretch; let it finish (one Whisper run at a time) and discard it.
                if (eager != null) try { await eager; } catch { /* superseded */ }
                eager = null;
                eagerAudio = null;
                var bounds = new List<int> { 0 };
                bounds.AddRange(cuts.Where(c => c > 0 && c < audio.Length));
                bounds.Add(audio.Length);
                var spoke = 0;
                for (var i = 0; i + 1 < bounds.Count; i++)
                {
                    var part = audio[bounds[i]..bounds[i + 1]];
                    // Each voice's run is asked on its own: a sentence and the game audio after it can share a stretch.
                    if (AskGate(part)) { onNotSpeech?.Invoke(await ReadNoise(part), part); continue; }
                    var partText = await recognize(part);
                    if (partText.Trim() is { Length: > 0 } said) { onText(said, part); spoke++; }
                    else onNotSpeech?.Invoke("", part);   // the speech model found no words in it: a sound
                }
                log?.Invoke($"Transcribed {audio.Length / (double)SampleRate:0.0}s of speech in {(clock.Elapsed - started).TotalSeconds:0.0}s, " +
                            $"split into {bounds.Count - 1} voice turns ({spoke} spoke)");
                return;
            }
            string text;
            if (eager != null && eagerAudio?.Length == audio.Length)
            {
                // The eager pass covered the whole utterance: usually already done, so the text
                // was ready before the flush clock even declared the utterance over.
                var wasDone = eager.IsCompleted;
                text = await eager;
                log?.Invoke($"Transcribed {audio.Length / (double)SampleRate:0.0}s of speech " +
                            (wasDone ? "during the wait (0.0s after flush)" : $"in {(clock.Elapsed - started).TotalSeconds:0.0}s (eager, still finishing)"));
            }
            else
            {
                // The stretch grew after the last eager pass started: let it finish (one Whisper
                // run at a time), discard it, and parse the full stretch.
                if (eager != null) try { await eager; } catch { /* superseded */ }
                text = await recognize(audio);
                log?.Invoke($"Transcribed {audio.Length / (double)SampleRate:0.0}s of speech in {(clock.Elapsed - started).TotalSeconds:0.0}s");
            }
            eager = null;
            eagerAudio = null;
            if (text.Trim() is { Length: > 0 } heardText) onText(heardText, audio);
            else onNotSpeech?.Invoke("", audio);   // the speech model found no words in it: a sound
        }

    }
}

/// <summary>
/// Speech-only cleanup: a small denoiser (sherpa-onnx GTCRN, ~0.5 MB) run on a clip the VAD already called speech, just
/// before the speech model reads it. It is never run on the raw stream: the room's sound is sensory input the sound tagger
/// hears as it is, and only what is being turned into words is cleaned. It strips non-voice sound under a voice (music,
/// game effects, hum), not other voices. Mix blends it with the clip as heard (1 = all denoised), since denoiser artifacts
/// can cost a speech model more words than the noise did: check with "Listener.exe asr-test" before switching it on.
/// </summary>
public sealed class SpeechCleaner : IDisposable
{
    readonly OfflineSpeechDenoiser _denoiser;
    readonly float _mix;
    readonly object _gate = new();

    public SpeechCleaner(string modelPath, float mix)
    {
        if (!File.Exists(modelPath)) throw new FileNotFoundException($"The denoiser model \"{modelPath}\" isn't there.", modelPath);
        var config = new OfflineSpeechDenoiserConfig();
        config.Model.Gtcrn.Model = modelPath;
        config.Model.NumThreads = 1;   // a tiny model; the ears must stay cheap
        config.Model.Provider = "cpu";
        _denoiser = new OfflineSpeechDenoiser(config);
        _mix = Math.Clamp(mix, 0f, 1f);
    }

    public float[] Clean(float[] audio)
    {
        if (audio.Length == 0 || _mix == 0) return audio;
        float[] denoised;
        lock (_gate) denoised = _denoiser.Run(audio, Transcriber.SampleRate).Samples;
        // The denoiser's frames can leave the output a few samples short: the clip as heard fills the tail.
        var output = new float[audio.Length];
        for (var i = 0; i < output.Length; i++)
            output[i] = i < denoised.Length ? _mix * denoised[i] + (1 - _mix) * audio[i] : audio[i];
        return output;
    }

    public void Dispose() => _denoiser.Dispose();
}
