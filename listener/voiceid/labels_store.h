// labels_store: the labelling window's database half, with no UI in it (so a console test can
// drive exactly what the window does). It reads and writes the voice tables of the claude_memory
// database (schema: home\claude_memory_schema.sql): voice_clips, voice_guesses, voice_splits, voice_unclear_text,
// voice_no_words.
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
constexpr int kNameChars = 64;     // an owner or model name, NUL included
constexpr int kMaxRows = 200000;   // rows one list load takes at most

// The retired WeSpeaker candidates (wespeaker-enrolled, -learned, -trained, before 2026-11-29): their old guesses
// stay in voice_guesses but are neither shown nor rated.
bool retired_model(const wchar_t* model);
extern const wchar_t kHomeModel[];       // L"home-trained": a layer over the home-built describer's voiceprints
                                         // (Listener: VoiceHead.cs); it names the voices
extern const wchar_t kLiveModel[];       // L"live"
extern const wchar_t kGateModel[];       // L"gate": the speech gate, "Speech" or "Not speech" (scored on just that)
extern const wchar_t kOther[];           // L"Other": a voice that is none of the named ones
extern const wchar_t kNotSpeech[];       // L"Not speech": no voice at all (music, TV, noise). A class of its own;
                                         // in the trust ratings it and Other count as one answer.
extern const wchar_t kSplit[];           // L"Split": cut into parts (voice_splits), each a clip of its own.
                                         // Never trained on, never scored; only split() sets it.
extern const wchar_t kUnclear[];         // L"Unclear": speech, but whose voice cannot be told (too muddy, too far).
                                         // Never trained on, never scored.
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
    uint8_t desktop;         // heard from what the machine played, not the mic (voice_clips.source = 'desktop')
    uint8_t no_words;        // the owner's voice, but no words in it: a laugh, a cough (voice_no_words)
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


// What to do to one clip. owner null = keep the clip's owner; text null = keep its text.
// words_unclear: Save or Identify marks the words as not known (the voice is; voice_unclear_text). Without it,
// a text that changes the clip's words clears that mark, and Un-identify always does.
// no_words: Identify marks the clip as the owner's voice with no words in it (voice_no_words); the owner must be
// a voice (not Not speech, Unclear or Split), or the clip is skipped. Any other Identify, and Un-identify, clears
// that mark; Save leaves it as it is.
struct Change {
    int64_t id;
    const wchar_t* owner;
    const wchar_t* text;
    bool words_unclear;
    bool no_words;
};

enum Action { kSave = 0, kIdentify = 1, kUnidentify = 2 };

struct Outcome {
    int32_t changed;    // clips updated
    int32_t skipped;    // clips left alone (no owner to identify them with, or gone)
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

// Applies one action to clips (sorted by id in place).
// A split clip is skipped by Save and Identify, and Un-identify undoes its split (unsplit's rules);
// no clip is given the owner Split here.
bool apply(sqlite3* db, Action action, Change* changes, int32_t n, Outcome* out, wchar_t* err, int errn);

// True when the database has the voice_splits table (older schemas do not: no splitting there).
bool has_splits(sqlite3* db);
// Cuts a clip's audio at the given times (seconds, any order; cuts closer than 0.2 s to an end or to each
// other are dropped) into parts: a WAV each beside the parent's (<name>.p1.wav, ...), and a clip row each
// (no percept, not a score clip, the parent's text, no voiceprint yet: Listener.exe clip-prints adds it),
// linked in voice_splits. The parent becomes identified with owner Split. parts gets the new clip ids (up to kMaxCuts + 1).
bool split(sqlite3* db, int64_t clip_id, const double* cuts, int32_t ncuts, int64_t* parts, int32_t* nparts,
           Outcome* out, wchar_t* err, int errn);
// The ids of a split clip's parts (direct parts only), in order. Returns how many (0 = not split).
int32_t parts_of(sqlite3* db, int64_t clip_id, int64_t* parts, int32_t max);

// A 16 kHz mono 16-bit PCM WAV's samples (HeapAlloc'd; free with free_wav).
bool read_wav(const wchar_t* path, int16_t** samples, int32_t* n, wchar_t* err, int errn);
void free_wav(int16_t* samples);
// True when the database has the voice_unclear_text table (older schemas do not: no Words unclear there).
bool has_unclear_text(sqlite3* db);
// True when the database has the voice_no_words table (older schemas do not: no Voice, no words there).
bool has_no_words(sqlite3* db);
// True for an owner that names a voice: not empty, and not Not speech, Unclear or Split. Other is a voice.
bool is_voice(const wchar_t* owner);

// Trust ratings of every model with guesses, each over the last `window` labelled clips it guessed on before
// they were labelled (every guess is made before its label, so each one is an honest test). Split and Unclear
// clips are not counted. Other and Not speech count as one answer, "not a known voice": either guess is right
// for either label. A clip marked Voice, no words is Not speech to the gate; a candidate is right on it with its
// owner's name or with "not a known voice".
int32_t ratings(sqlite3* db, int32_t window, Rating* out, int32_t max);

// Local time as 'YYYY-MM-DD HH:MM:SS'.
void now_text(wchar_t out[20]);
// Case-insensitive equality, as the database's NOCASE compares (ordinal, ignoring case).
bool same_name(const wchar_t* a, const wchar_t* b);

}  // namespace labels
