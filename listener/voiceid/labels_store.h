// labels_store: the labelling window's database half, with no UI in it (so a console test can
// drive exactly what the window does). It reads and writes three tables of the claude_memory
// database (schema: home\claude_memory_schema.sql): voice_clips, voice_guesses, voice_profiles.
//
// The database is shared with the running listener and with Claude sessions, in WAL mode: every
// write is one short BEGIN IMMEDIATE transaction under a 5 s busy timeout, and a busy database is
// reported, never waited out.
#pragma once

#include <stdint.h>

#include "voiceid.h"

struct sqlite3;

namespace labels {

constexpr int kMaxModels = 6;      // guess columns the window shows
constexpr int kMaxVoices = 64;     // learned profiles per model
constexpr int kMaxDim = 1024;      // voiceprint length (WeSpeaker ResNet34: 256)
constexpr int kNameChars = 64;     // an owner or model name, NUL included
constexpr int kMaxRows = 200000;   // rows one list load takes at most

extern const wchar_t kEnrolledModel[];   // L"wespeaker-enrolled"
extern const wchar_t kLearnedModel[];    // L"wespeaker-learned"
extern const wchar_t kTrainedModel[];    // L"wespeaker-trained" (Listener: VoiceHead.cs)
extern const wchar_t kHomeModel[];       // L"home-trained" (the same layer over the home-built describer's voiceprints)
extern const wchar_t kLiveModel[];       // L"live"
extern const wchar_t kGateModel[];       // L"gate": the speech gate, "Speech" or "Not speech" (scored on just that)
extern const wchar_t kOther[];           // L"Other": the label with no profile of its own
extern const wchar_t kNotSpeech[];       // L"Not speech": no voice at all (music, TV, noise). Never learned
                                         // (not even as Other) and never scored in the trust ratings.
extern const wchar_t kSplit[];           // L"Split": cut into parts (voice_splits), each a clip of its own.
                                         // Never learned, never scored; only split() sets it.
extern const wchar_t kUnclear[];         // L"Unclear": speech, but whose voice cannot be told (too muddy, too far).
                                         // Never learned, never trained on, never scored.
constexpr int kMaxCuts = 31;             // cut points one split takes (32 parts)

enum Filter { kOpen = 0, kOpenScore = 1, kIdentified = 2, kAll = 3 };

// One clip as listed. Strings are offsets into Clips::text (-1 = none).
struct Row {
    int64_t id;
    int32_t heard;        // heard_at, 'YYYY-MM-DD HH:MM:SS'
    int32_t heard_text;   // as transcribed
    int32_t corrected;    // as corrected (-1 = the transcription stands)
    int32_t owner;        // as labelled (-1 = not labelled)
    int32_t path;         // the WAV (-1 = audio deleted)
    int32_t guess[kMaxModels];
    float   score[kMaxModels];
    float   duration;
    uint8_t score_clip;
    uint8_t identified;
    uint8_t has_print;
    uint8_t words_unclear;   // the speaker is known but the words are not (voice_unclear_text)
};

// UTF-16 strings, each NUL-terminated, packed end to end.
struct Arena {
    wchar_t* p;
    int32_t n;
    int32_t cap;
};

struct Clips {
    Row* rows;
    int32_t count;
    int32_t cap;
    Arena text;
    int32_t models;                          // guess columns, in display order
    wchar_t model[kMaxModels][kNameChars];
    int64_t max_id;                          // newest clip id seen by the load
};

// One model's learned profiles, in memory.
struct Profiles {
    int32_t voices;
    int32_t dim;
    wchar_t owner[kMaxVoices][kNameChars];
    vid_stats stats[kMaxVoices];
    float means[kMaxVoices * kMaxDim];   // voice v at means + v * dim
};

// What to do to one clip. owner null = keep the clip's owner; text null = keep its text.
// words_unclear: Save or Identify marks the words as not known (the voice is; voice_unclear_text). Without it,
// a text that changes the clip's words clears that mark, and Un-identify always does.
struct Change {
    int64_t id;
    const wchar_t* owner;
    const wchar_t* text;
    bool words_unclear;
};

enum Action { kSave = 0, kIdentify = 1, kUnidentify = 2 };

struct Outcome {
    int32_t changed;    // clips updated
    int32_t skipped;    // clips left alone (no owner to identify them with, or gone)
    int32_t learned;    // voiceprints folded into the learned profiles incrementally
    int32_t rebuilt;    // 1 when an already identified clip changed and the profiles were rebuilt
};

struct Rating {
    wchar_t model[kNameChars];
    vid_trust trust;      // over the labelled clips it guessed on before they were labelled
    int32_t window_clips; // = trust.scored
    int32_t abstained;    // always 0 (kept for the layout)
};

// Opens an existing database read-write with the busy timeout, foreign keys on, and memdb's now().
// Fails with a message if the voice tables are not there yet.
bool open(const wchar_t* path, sqlite3** db, wchar_t* err, int errn);
void close(sqlite3* db);

void clips_init(Clips* c);
void clips_free(Clips* c);
// The string at an offset (L"" for -1).
const wchar_t* str(const Clips* c, int32_t off);
// Appends a string to the arena; returns its offset (-1 if out of memory).
int32_t intern(Clips* c, const wchar_t* s);

bool load(sqlite3* db, Filter filter, bool newest_first, Clips* out, wchar_t* err, int errn);
// Clips newer than max_id (for the "new since refresh" count).
int64_t count_newer(sqlite3* db, int64_t max_id);

// Owner names in use (labels first, most used first; then guessed names, capitalised; Other last if
// absent), merged ignoring case so one person never gets two spellings. Returns how many.
int32_t names(sqlite3* db, wchar_t (*out)[kNameChars], int32_t max);

// Applies one action to clips (sorted by id in place). Learns incrementally when it can; rebuilds
// the learned profiles when an identified clip's owner changes or it is un-identified.
// A split clip is skipped by Save and Identify, and Un-identify undoes its split (unsplit's rules);
// no clip is given the owner Split here.
bool apply(sqlite3* db, Action action, Change* changes, int32_t n, Outcome* out, wchar_t* err, int errn);

// True when the database has the voice_splits table (older schemas do not: no splitting there).
bool has_splits(sqlite3* db);
// Cuts a clip's audio at the given times (seconds, any order; cuts closer than 0.2 s to an end or to each
// other are dropped) into parts: a WAV each beside the parent's (<name>.p1.wav, ...), and a clip row each
// (no percept, not a score clip, the parent's text, no voiceprint yet: Listener.exe clip-prints adds it),
// linked in voice_splits. The parent becomes identified with owner Split; if it was identified as a voice,
// the learned profiles are rebuilt without it. parts gets the new clip ids (up to kMaxCuts + 1).
bool split(sqlite3* db, int64_t clip_id, const double* cuts, int32_t ncuts, int64_t* parts, int32_t* nparts,
           Outcome* out, wchar_t* err, int errn);
// The ids of a split clip's parts (direct parts only), in order. Returns how many (0 = not split).
int32_t parts_of(sqlite3* db, int64_t clip_id, int64_t* parts, int32_t max);

// A 16 kHz mono 16-bit PCM WAV's samples (HeapAlloc'd; free with free_wav).
bool read_wav(const wchar_t* path, int16_t** samples, int32_t* n, wchar_t* err, int errn);
void free_wav(int16_t* samples);
// Rebuilds the learned profiles from every identified clip's voiceprint, in identified order.
bool rebuild(sqlite3* db, wchar_t* err, int errn);

bool load_profiles(sqlite3* db, const wchar_t* model, Profiles* p);
// True when the database has the voice_unclear_text table (older schemas do not: no Words unclear there).
bool has_unclear_text(sqlite3* db);

// Trust ratings of every model with guesses, each over the last `window` labelled clips it guessed on before
// they were labelled (every guess is made before its label, so each one is an honest test). Split and Unclear
// clips are not counted. Other and Not speech count as one answer, "not a known voice": either guess is right
// for either label.
int32_t ratings(sqlite3* db, int32_t window, Rating* out, int32_t max);

// Local time as 'YYYY-MM-DD HH:MM:SS'.
void now_text(wchar_t out[20]);
// Case-insensitive equality, as the database's NOCASE compares (ordinal, ignoring case).
bool same_name(const wchar_t* a, const wchar_t* b);

}  // namespace labels
