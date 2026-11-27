// labels_store: see labels_store.h. SQLite is Windows' own winsqlite3.dll (the engine memdb drives),
// through the Windows SDK's header and import library.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <winsqlite/winsqlite3.h>

#include <stdio.h>
#include <string.h>
#include <wchar.h>

#include "labels_store.h"

namespace labels {

const wchar_t kEnrolledModel[] = L"wespeaker-enrolled";
const wchar_t kLearnedModel[] = L"wespeaker-learned";
const wchar_t kLiveModel[] = L"live";
const wchar_t kOther[] = L"Other";
const wchar_t kNotSpeech[] = L"Not speech";

namespace {

// A prepared statement that finalizes itself.
struct Stmt {
    sqlite3_stmt* s = nullptr;
    ~Stmt() {
        if (s) sqlite3_finalize(s);
    }
    bool prepare(sqlite3* db, const wchar_t* sql) {
        if (s) sqlite3_finalize(s);
        s = nullptr;
        return sqlite3_prepare16_v2(db, sql, -1, &s, nullptr) == SQLITE_OK;
    }
    int step() { return sqlite3_step(s); }
    void reset() {
        sqlite3_reset(s);
        sqlite3_clear_bindings(s);
    }
    void text(int i, const wchar_t* v) {
        if (v) sqlite3_bind_text16(s, i, v, -1, SQLITE_TRANSIENT);
        else sqlite3_bind_null(s, i);
    }
    void i64(int i, int64_t v) { sqlite3_bind_int64(s, i, v); }
    void real(int i, double v) { sqlite3_bind_double(s, i, v); }
    void blob(int i, const void* p, int n) { sqlite3_bind_blob(s, i, p, n, SQLITE_TRANSIENT); }
    const wchar_t* col_text(int i) { return (const wchar_t*)sqlite3_column_text16(s, i); }
    bool null(int i) { return sqlite3_column_type(s, i) == SQLITE_NULL; }
};

void set_err(sqlite3* db, wchar_t* err, int errn, const wchar_t* what) {
    if (!err || errn <= 0) return;
    const wchar_t* msg = db ? (const wchar_t*)sqlite3_errmsg16(db) : L"";
    int code = db ? sqlite3_extended_errcode(db) : 0;
    if ((code & 0xff) == SQLITE_BUSY || (code & 0xff) == SQLITE_LOCKED)
        swprintf(err, errn, L"%ls: the database is busy (another writer held it for 5 s). Try again.", what);
    else
        swprintf(err, errn, L"%ls: %ls", what, msg);
}

bool exec(sqlite3* db, const char* sql) { return sqlite3_exec(db, sql, nullptr, nullptr, nullptr) == SQLITE_OK; }

void now_fn(sqlite3_context* ctx, int, sqlite3_value**) {
    wchar_t t[20];
    now_text(t);
    sqlite3_result_text16(ctx, t, -1, SQLITE_TRANSIENT);
}

void copy_name(wchar_t* dst, const wchar_t* src) {
    int i = 0;
    if (src)
        for (; src[i] && i < kNameChars - 1; ++i) dst[i] = src[i];
    dst[i] = 0;
}

bool grow_arena(Arena* a, int32_t need) {
    if (a->n + need <= a->cap) return true;
    int32_t cap = a->cap ? a->cap : 1 << 16;
    while (cap < a->n + need) cap *= 2;
    void* p = a->p ? HeapReAlloc(GetProcessHeap(), 0, a->p, (SIZE_T)cap * sizeof(wchar_t))
                   : HeapAlloc(GetProcessHeap(), 0, (SIZE_T)cap * sizeof(wchar_t));
    if (!p) return false;
    a->p = (wchar_t*)p;
    a->cap = cap;
    return true;
}

int32_t find_voice(const Profiles* p, const wchar_t* owner) {
    for (int32_t v = 0; v < p->voices; ++v)
        if (same_name(p->owner[v], owner)) return v;
    return -1;
}

// Folds one labelled voiceprint into the profiles. Returns false when it cannot (wrong length, full).
bool learn_one(Profiles* p, const wchar_t* owner, const void* blob, int bytes) {
    if (!owner || !owner[0] || !blob || bytes <= 0 || bytes % 4) return false;
    if (same_name(owner, kNotSpeech)) return false;   // not a voice: no profile, and not a miss for any voice
    int32_t dim = bytes / 4;
    if (dim > kMaxDim) return false;
    if (p->dim == 0) p->dim = dim;
    if (dim != p->dim) return false;
    float print[kMaxDim];
    memcpy(print, blob, (size_t)bytes);
    int32_t v = -1;
    if (!same_name(owner, kOther)) {
        v = find_voice(p, owner);
        if (v < 0) {
            if (p->voices >= kMaxVoices) return false;
            v = p->voices++;
            copy_name(p->owner[v], owner);
            memset(&p->stats[v], 0, sizeof(vid_stats));
            memset(p->means + (int64_t)v * dim, 0, sizeof(float) * dim);
        }
    }
    vid_learn(print, dim, p->means, p->stats, p->voices, v);
    return true;
}

bool save_profiles(sqlite3* db, const wchar_t* model, const Profiles* p) {
    Stmt st;
    if (!st.prepare(db,
            L"INSERT INTO voice_profiles (model, owner, clip_count, mean_vector, hit_count, hit_mean, hit_m2, "
            L"miss_count, miss_mean, miss_m2, spread, bar, updated_at) VALUES (?1,?2,?3,?4,?5,?6,?7,?8,?9,?10,?11,?12,?13) "
            L"ON CONFLICT (model, owner) DO UPDATE SET clip_count = excluded.clip_count, mean_vector = excluded.mean_vector, "
            L"hit_count = excluded.hit_count, hit_mean = excluded.hit_mean, hit_m2 = excluded.hit_m2, "
            L"miss_count = excluded.miss_count, miss_mean = excluded.miss_mean, miss_m2 = excluded.miss_m2, "
            L"spread = excluded.spread, bar = excluded.bar, updated_at = excluded.updated_at"))
        return false;
    vid_rules rules;
    vid_default_rules(&rules);
    wchar_t now[20];
    now_text(now);
    for (int32_t v = 0; v < p->voices; ++v) {
        const vid_stats& s = p->stats[v];
        st.reset();
        st.text(1, model);
        st.text(2, p->owner[v]);
        st.i64(3, s.count);
        st.blob(4, p->means + (int64_t)v * p->dim, p->dim * 4);
        st.i64(5, s.hit_count);
        st.real(6, s.hit_mean);
        st.real(7, s.hit_m2);
        st.i64(8, s.miss_count);
        st.real(9, s.miss_mean);
        st.real(10, s.miss_m2);
        st.real(11, vid_spread(s.hit_m2, s.hit_count));
        st.real(12, vid_bar(&s, &rules));
        st.text(13, now);
        if (st.step() != SQLITE_DONE) return false;
    }
    return true;
}

// Rebuild inside an open transaction.
bool rebuild_in(sqlite3* db, Profiles* p) {
    Stmt del;
    if (!del.prepare(db, L"DELETE FROM voice_profiles WHERE model = ?1")) return false;
    del.text(1, kLearnedModel);
    if (del.step() != SQLITE_DONE) return false;
    p->voices = 0;
    p->dim = 0;
    Stmt st;
    if (!st.prepare(db,
            L"SELECT owner, voiceprint FROM voice_clips WHERE identified_at IS NOT NULL AND owner IS NOT NULL "
            L"AND owner <> '' AND voiceprint IS NOT NULL ORDER BY identified_seq, identified_at, id"))
        return false;
    int rc;
    while ((rc = st.step()) == SQLITE_ROW)
        learn_one(p, st.col_text(0), sqlite3_column_blob(st.s, 1), sqlite3_column_bytes(st.s, 1));
    if (rc != SQLITE_DONE) return false;
    return save_profiles(db, kLearnedModel, p);
}

Profiles* scratch_profiles() {
    static Profiles* p = nullptr;
    if (!p) p = (Profiles*)HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, sizeof(Profiles));
    return p;
}

}  // namespace

void now_text(wchar_t out[20]) {
    SYSTEMTIME t;
    GetLocalTime(&t);
    swprintf(out, 20, L"%04u-%02u-%02u %02u:%02u:%02u", t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond);
}

bool same_name(const wchar_t* a, const wchar_t* b) {
    if (!a || !b) return false;
    // ASCII-only folding, exactly as SQLite's NOCASE compares.
    for (;; ++a, ++b) {
        wchar_t x = *a, y = *b;
        if (x >= L'A' && x <= L'Z') x = (wchar_t)(x + 32);
        if (y >= L'A' && y <= L'Z') y = (wchar_t)(y + 32);
        if (x != y) return false;
        if (!x) return true;
    }
}

bool open(const wchar_t* path, sqlite3** out, wchar_t* err, int errn) {
    *out = nullptr;
    if (GetFileAttributesW(path) == INVALID_FILE_ATTRIBUTES) {
        swprintf(err, errn, L"The database %ls is not there.", path);
        return false;
    }
    sqlite3* db = nullptr;
    if (sqlite3_open16(path, &db) != SQLITE_OK) {
        set_err(db, err, errn, L"Opening the database");
        sqlite3_close(db);
        return false;
    }
    sqlite3_busy_timeout(db, 5000);
    exec(db, "PRAGMA foreign_keys = ON;");
    sqlite3_create_function_v2(db, "now", 0, SQLITE_UTF8, nullptr, now_fn, nullptr, nullptr, nullptr);
    Stmt st;
    int tables = 0;
    if (st.prepare(db, L"SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name IN ('voice_clips','voice_guesses','voice_profiles')") &&
        st.step() == SQLITE_ROW)
        tables = sqlite3_column_int(st.s, 0);
    if (tables != 3) {
        swprintf(err, errn,
                 L"%ls has no voice tables yet (voice_clips, voice_guesses, voice_profiles). "
                 L"Apply home\\claude_memory_schema.sql (install.ps1 does) first.", path);
        sqlite3_close(db);
        return false;
    }
    *out = db;
    return true;
}

void close(sqlite3* db) {
    if (db) sqlite3_close(db);
}

void clips_init(Clips* c) { memset(c, 0, sizeof(*c)); }

void clips_free(Clips* c) {
    if (c->rows) HeapFree(GetProcessHeap(), 0, c->rows);
    if (c->text.p) HeapFree(GetProcessHeap(), 0, c->text.p);
    clips_init(c);
}

const wchar_t* str(const Clips* c, int32_t off) { return off < 0 || !c->text.p ? L"" : c->text.p + off; }

int32_t intern(Clips* c, const wchar_t* s) {
    if (!s) return -1;
    int32_t len = (int32_t)wcslen(s);
    if (!grow_arena(&c->text, len + 1)) return -1;
    int32_t at = c->text.n;
    memcpy(c->text.p + at, s, sizeof(wchar_t) * (len + 1));
    c->text.n += len + 1;
    return at;
}

bool load(sqlite3* db, Filter filter, bool newest_first, Clips* out, wchar_t* err, int errn) {
    out->count = 0;
    out->text.n = 0;
    out->models = 0;
    out->max_id = 0;

    // The guess columns: the known candidates first, then any other model, alphabetically.
    {
        const wchar_t* known[3] = {kEnrolledModel, kLearnedModel, kLiveModel};
        Stmt st;
        if (!st.prepare(db, L"SELECT DISTINCT model FROM voice_guesses ORDER BY model")) {
            set_err(db, err, errn, L"Reading the models");
            return false;
        }
        wchar_t found[kMaxModels * 2][kNameChars];
        int nfound = 0;
        while (st.step() == SQLITE_ROW && nfound < kMaxModels * 2) copy_name(found[nfound++], st.col_text(0));
        for (int k = 0; k < 3; ++k) copy_name(out->model[out->models++], known[k]);
        for (int i = 0; i < nfound && out->models < kMaxModels; ++i) {
            bool dup = false;
            for (int k = 0; k < out->models; ++k) dup = dup || same_name(found[i], out->model[k]);
            if (!dup) copy_name(out->model[out->models++], found[i]);
        }
    }

    const wchar_t* where = filter == kOpen         ? L"c.identified_at IS NULL"
                           : filter == kOpenScore  ? L"c.identified_at IS NULL AND c.is_score_clip = 1"
                           : filter == kIdentified ? L"c.identified_at IS NOT NULL"
                                                   : L"1";
    wchar_t sql[4096];
    int at = swprintf(sql, 4096, L"SELECT count(*) FROM voice_clips c WHERE %ls", where);
    int64_t total = 0;
    {
        Stmt st;
        if (!st.prepare(db, sql) || st.step() != SQLITE_ROW) {
            set_err(db, err, errn, L"Counting clips");
            return false;
        }
        total = sqlite3_column_int64(st.s, 0);
    }
    if (total > kMaxRows) total = kMaxRows;
    int32_t want = (int32_t)total + 64;
    if (out->cap < want) {
        void* p = out->rows ? HeapReAlloc(GetProcessHeap(), 0, out->rows, sizeof(Row) * (SIZE_T)want)
                            : HeapAlloc(GetProcessHeap(), 0, sizeof(Row) * (SIZE_T)want);
        if (!p) {
            swprintf(err, errn, L"Out of memory for %d clips.", want);
            return false;
        }
        out->rows = (Row*)p;
        out->cap = want;
    }
    if (!grow_arena(&out->text, (int32_t)total * 96 + 1024)) {
        swprintf(err, errn, L"Out of memory for the clips' text.");
        return false;
    }

    at = swprintf(sql, 4096,
                  L"SELECT c.id, c.heard_at, c.duration_s, c.is_score_clip, c.identified_at IS NOT NULL, "
                  L"c.voiceprint IS NOT NULL, c.wav_path, c.heard_text, c.corrected_text, c.owner");
    for (int m = 0; m < out->models; ++m) at += swprintf(sql + at, 4096 - at, L", g%d.guess, g%d.score", m, m);
    at += swprintf(sql + at, 4096 - at, L" FROM voice_clips c");
    for (int m = 0; m < out->models; ++m)
        at += swprintf(sql + at, 4096 - at, L" LEFT JOIN voice_guesses g%d ON g%d.clip_id = c.id AND g%d.model = ?%d", m, m, m, m + 1);
    swprintf(sql + at, 4096 - at, L" WHERE %ls ORDER BY c.heard_at %ls, c.id %ls LIMIT %d", where,
             newest_first ? L"DESC" : L"ASC", newest_first ? L"DESC" : L"ASC", kMaxRows);

    Stmt st;
    if (!st.prepare(db, sql)) {
        set_err(db, err, errn, L"Reading clips");
        return false;
    }
    for (int m = 0; m < out->models; ++m) st.text(m + 1, out->model[m]);
    int rc;
    while ((rc = st.step()) == SQLITE_ROW && out->count < out->cap) {
        Row& r = out->rows[out->count];
        r.id = sqlite3_column_int64(st.s, 0);
        r.heard = intern(out, st.col_text(1));
        r.duration = (float)sqlite3_column_double(st.s, 2);
        r.score_clip = (uint8_t)sqlite3_column_int(st.s, 3);
        r.identified = (uint8_t)sqlite3_column_int(st.s, 4);
        r.has_print = (uint8_t)sqlite3_column_int(st.s, 5);
        r.pad = 0;
        r.path = st.null(6) ? -1 : intern(out, st.col_text(6));
        r.heard_text = intern(out, st.col_text(7));
        r.corrected = st.null(8) ? -1 : intern(out, st.col_text(8));
        r.owner = st.null(9) ? -1 : intern(out, st.col_text(9));
        for (int m = 0; m < kMaxModels; ++m) {
            r.guess[m] = -1;
            r.score[m] = 0;
        }
        for (int m = 0; m < out->models; ++m) {
            int col = 10 + m * 2;
            if (st.null(col)) continue;
            r.guess[m] = intern(out, st.col_text(col));
            r.score[m] = st.null(col + 1) ? 0.0f : (float)sqlite3_column_double(st.s, col + 1);
        }
        if (r.heard < 0 || r.heard_text < 0) {
            swprintf(err, errn, L"Out of memory for the clips' text.");
            return false;
        }
        if (r.id > out->max_id) out->max_id = r.id;
        ++out->count;
    }
    if (rc != SQLITE_ROW && rc != SQLITE_DONE) {
        set_err(db, err, errn, L"Reading clips");
        return false;
    }
    Stmt top;
    if (top.prepare(db, L"SELECT coalesce(max(id), 0) FROM voice_clips") && top.step() == SQLITE_ROW) {
        int64_t newest = sqlite3_column_int64(top.s, 0);
        if (newest > out->max_id) out->max_id = newest;
    }
    return true;
}

int64_t count_newer(sqlite3* db, int64_t max_id) {
    Stmt st;
    if (!st.prepare(db, L"SELECT count(*) FROM voice_clips WHERE id > ?1")) return 0;
    st.i64(1, max_id);
    return st.step() == SQLITE_ROW ? sqlite3_column_int64(st.s, 0) : 0;
}

int32_t names(sqlite3* db, wchar_t (*out)[kNameChars], int32_t max) {
    int32_t n = 0;
    auto add = [&](const wchar_t* s, bool capitalise) {
        if (!s || !s[0] || n >= max) return;
        for (int32_t i = 0; i < n; ++i)
            if (same_name(out[i], s)) return;
        copy_name(out[n], s);
        if (capitalise && out[n][0] >= L'a' && out[n][0] <= L'z') out[n][0] = (wchar_t)(out[n][0] - 32);
        ++n;
    };
    Stmt st;
    if (st.prepare(db, L"SELECT owner FROM voice_clips WHERE owner IS NOT NULL AND owner <> '' "
                       L"GROUP BY owner ORDER BY count(*) DESC, owner"))
        while (st.step() == SQLITE_ROW) add(st.col_text(0), false);
    if (st.prepare(db, L"SELECT guess FROM voice_guesses GROUP BY guess ORDER BY count(*) DESC, guess"))
        while (st.step() == SQLITE_ROW) add(st.col_text(0), true);
    add(kOther, false);
    return n;
}

bool load_profiles(sqlite3* db, const wchar_t* model, Profiles* p) {
    p->voices = 0;
    p->dim = 0;
    Stmt st;
    if (!st.prepare(db, L"SELECT owner, clip_count, mean_vector, hit_count, hit_mean, hit_m2, miss_count, miss_mean, miss_m2 "
                        L"FROM voice_profiles WHERE model = ?1 ORDER BY clip_count DESC, owner"))
        return false;
    st.text(1, model);
    int rc;
    while ((rc = st.step()) == SQLITE_ROW && p->voices < kMaxVoices) {
        int bytes = sqlite3_column_bytes(st.s, 2);
        int dim = bytes / 4;
        if (bytes % 4 || dim <= 0 || dim > kMaxDim) continue;
        if (p->dim == 0) p->dim = dim;
        if (dim != p->dim) continue;
        int32_t v = p->voices++;
        copy_name(p->owner[v], st.col_text(0));
        memcpy(p->means + (int64_t)v * dim, sqlite3_column_blob(st.s, 2), (size_t)bytes);
        vid_stats& s = p->stats[v];
        s.count = sqlite3_column_int(st.s, 1);
        s.hit_count = sqlite3_column_int(st.s, 3);
        s.hit_mean = sqlite3_column_double(st.s, 4);
        s.hit_m2 = sqlite3_column_double(st.s, 5);
        s.miss_count = sqlite3_column_int(st.s, 6);
        s.reserved = 0;
        s.miss_mean = sqlite3_column_double(st.s, 7);
        s.miss_m2 = sqlite3_column_double(st.s, 8);
    }
    return rc == SQLITE_ROW || rc == SQLITE_DONE;
}

bool rebuild(sqlite3* db, wchar_t* err, int errn) {
    Profiles* p = scratch_profiles();
    if (!p) {
        swprintf(err, errn, L"Out of memory for the profiles.");
        return false;
    }
    if (!exec(db, "BEGIN IMMEDIATE;")) {
        set_err(db, err, errn, L"Rebuilding the learned profiles");
        return false;
    }
    if (!rebuild_in(db, p) || !exec(db, "COMMIT;")) {
        set_err(db, err, errn, L"Rebuilding the learned profiles");
        exec(db, "ROLLBACK;");
        return false;
    }
    return true;
}

bool apply(sqlite3* db, Action action, Change* ch, int32_t n, Outcome* out, wchar_t* err, int errn) {
    memset(out, 0, sizeof(*out));
    // Ascending id, so a batch learns in the same order a rebuild would replay it.
    for (int32_t i = 1; i < n; ++i) {
        Change c = ch[i];
        int32_t j = i;
        for (; j > 0 && ch[j - 1].id > c.id; --j) ch[j] = ch[j - 1];
        ch[j] = c;
    }
    Profiles* p = scratch_profiles();
    if (!p) {
        swprintf(err, errn, L"Out of memory for the profiles.");
        return false;
    }
    if (!exec(db, "BEGIN IMMEDIATE;")) {
        set_err(db, err, errn, L"Saving");
        return false;
    }
    bool ok = action != kIdentify || load_profiles(db, kLearnedModel, p);
    bool need_rebuild = false;
    wchar_t now[20];
    now_text(now);

    Stmt get, upd;
    ok = ok && get.prepare(db, L"SELECT identified_at IS NOT NULL, owner, voiceprint FROM voice_clips WHERE id = ?1");
    const wchar_t* sql =
        action == kSave
            ? L"UPDATE voice_clips SET owner = coalesce(?2, owner), corrected_text = CASE WHEN ?3 IS NULL THEN corrected_text "
              L"WHEN ?3 = heard_text THEN NULL ELSE ?3 END WHERE id = ?1"
        : action == kIdentify
            ? L"UPDATE voice_clips SET owner = coalesce(?2, owner), corrected_text = CASE WHEN ?3 IS NULL THEN corrected_text "
              L"WHEN ?3 = heard_text THEN NULL ELSE ?3 END, identified_at = coalesce(identified_at, ?4), "
              L"identified_seq = coalesce(identified_seq, (SELECT coalesce(max(identified_seq), 0) + 1 FROM voice_clips)) WHERE id = ?1"
            : L"UPDATE voice_clips SET identified_at = NULL, identified_seq = NULL WHERE id = ?1";
    ok = ok && upd.prepare(db, sql);

    for (int32_t i = 0; ok && i < n; ++i) {
        get.reset();
        get.i64(1, ch[i].id);
        int rc = get.step();
        if (rc == SQLITE_DONE) {
            ++out->skipped;
            continue;
        }
        if (rc != SQLITE_ROW) {
            ok = false;
            break;
        }
        bool was = sqlite3_column_int(get.s, 0) != 0;
        wchar_t old_owner[kNameChars];
        copy_name(old_owner, get.null(1) ? L"" : get.col_text(1));
        const wchar_t* owner = ch[i].owner && ch[i].owner[0] ? ch[i].owner : nullptr;
        const wchar_t* final_owner = owner ? owner : old_owner;
        if (action == kIdentify && !final_owner[0]) {
            ++out->skipped;
            continue;
        }
        if (action == kUnidentify && !was) {
            ++out->skipped;
            continue;
        }
        // Learn before the UPDATE moves the statement on (the blob belongs to `get`).
        if (action == kIdentify && !was) {
            if (!get.null(2) && learn_one(p, final_owner, sqlite3_column_blob(get.s, 2), sqlite3_column_bytes(get.s, 2)))
                ++out->learned;
        }
        if (was && (action == kUnidentify || !same_name(final_owner, old_owner))) need_rebuild = true;
        upd.reset();
        upd.i64(1, ch[i].id);
        if (action != kUnidentify) {
            upd.text(2, owner);
            upd.text(3, ch[i].text);
            if (action == kIdentify) upd.text(4, now);
        }
        if (upd.step() != SQLITE_DONE) {
            ok = false;
            break;
        }
        ++out->changed;
    }
    if (ok) {
        if (need_rebuild) {
            ok = rebuild_in(db, p);
            out->rebuilt = 1;
        } else if (out->learned > 0) {
            ok = save_profiles(db, kLearnedModel, p);
        }
    }
    if (!ok || !exec(db, "COMMIT;")) {
        set_err(db, err, errn, L"Saving");
        exec(db, "ROLLBACK;");
        memset(out, 0, sizeof(*out));
        return false;
    }
    return true;
}

int32_t ratings(sqlite3* db, int32_t window, Rating* out, int32_t max) {
    wchar_t models[kMaxModels * 2][kNameChars];
    int32_t nm = 0;
    {
        Stmt st;
        if (!st.prepare(db, L"SELECT DISTINCT model FROM voice_guesses")) return 0;
        while (st.step() == SQLITE_ROW && nm < kMaxModels * 2) copy_name(models[nm++], st.col_text(0));
    }
    // Known candidates first, in the list's order.
    const wchar_t* known[3] = {kEnrolledModel, kLearnedModel, kLiveModel};
    wchar_t order[kMaxModels * 2][kNameChars];
    int32_t no = 0;
    for (int k = 0; k < 3; ++k)
        for (int32_t i = 0; i < nm; ++i)
            if (same_name(models[i], known[k])) copy_name(order[no++], models[i]);
    for (int32_t i = 0; i < nm; ++i) {
        bool dup = false;
        for (int32_t k = 0; k < no; ++k) dup = dup || same_name(models[i], order[k]);
        if (!dup) copy_name(order[no++], models[i]);
    }

    static uint8_t outcomes[100000];
    if (window > 100000) window = 100000;
    int32_t n = 0;
    Stmt st;
    if (!st.prepare(db,
            L"SELECT g.guess IS NULL, g.guess = c.owner COLLATE NOCASE FROM "
            L"(SELECT id, owner, heard_at FROM voice_clips WHERE is_score_clip = 1 AND identified_at IS NOT NULL "
            L"AND owner IS NOT NULL AND owner <> '' AND owner <> ?3 COLLATE NOCASE ORDER BY heard_at DESC, id DESC LIMIT ?1) c "
            L"LEFT JOIN voice_guesses g ON g.clip_id = c.id AND g.model = ?2 ORDER BY c.heard_at DESC, c.id DESC"))
        return 0;
    for (int32_t i = 0; i < no && n < max; ++i) {
        st.reset();
        st.i64(1, window);
        st.text(2, order[i]);
        st.text(3, kNotSpeech);
        int32_t k = 0, abstained = 0, clips = 0;
        while (st.step() == SQLITE_ROW) {
            ++clips;
            if (sqlite3_column_int(st.s, 0)) {
                ++abstained;
                continue;
            }
            outcomes[k++] = (uint8_t)(sqlite3_column_int(st.s, 1) != 0);
        }
        Rating& r = out[n++];
        copy_name(r.model, order[i]);
        vid_trust_rate(outcomes, k, window, &r.trust);
        r.window_clips = clips;
        r.abstained = abstained;
    }
    return n;
}

}  // namespace labels
