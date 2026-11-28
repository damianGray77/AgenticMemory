// VoiceLabeller: the labelling window for the listener's kept speech clips. Plain Win32, no UI library.
//
// Lists clips (newest first; click the Heard header to flip), each with every candidate model's guess
// and score, the label and the text. Pick one clip, play it with the Play button (nothing plays on its
// own: not on selecting, not on double-clicking), correct whose voice it is (the owner box
// offers the names already used, and takes a new one) and correct its text; Identified marks it done,
// teaching the learned candidate at once. Pick a run of clips (shift-click, or From/To + Select) to
// give them all one owner, or leave the owner box empty to identify each with its own guess.
// The bottom lines show each candidate's trust rating over the last 200 clips it guessed before they were labelled.
//
//   VoiceLabeller.exe [--db <path>]   default: %CLAUDE_MEMORY_DB%, else the "Database" in the
//                                     listener.json one folder up, else ~\.claude\claude_memory.db
//
// Not speech marks the selected clips as no voice at all (music, TV, noise): done, never learned, never
// scored. Unclear marks speech whose voice cannot be told (too muddy, too far): done, and likewise never
// learned or scored. Words unclear identifies the voice in the owner box but marks the words as not known, so
// the clip teaches the voice candidates while its text is never taken as checked. Un-identify takes any of them back.
//
// Keys: Ctrl+Enter identified, Ctrl+N not speech, Ctrl+U unclear, Ctrl+W words unclear, Ctrl+S save, Ctrl+Space play, Esc stop, F5 refresh.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <commctrl.h>
#include <mmsystem.h>
#include <shellapi.h>
#include <windowsx.h>

#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>

#include "labels_store.h"

#pragma comment(linker, "\"/manifestdependency:type='win32' name='Microsoft.Windows.Common-Controls' version='6.0.0.0' processorArchitecture='*' publicKeyToken='6595b64144ccf1df' language='*'\"")

namespace {

enum : int {
    IDC_FILTER = 101, IDC_REFRESH, IDC_FROM, IDC_TO, IDC_SELECT, IDC_STATUS,
    IDC_LIST = 110,
    IDC_WAVE = 111,
    IDC_OWNER = 121, IDC_PLAY, IDC_STOP, IDC_SAVE = 125, IDC_IDENTIFY, IDC_UNIDENTIFY, IDC_NOTSPEECH, IDC_SPLIT,
    IDC_TEXT = 131, IDC_UNCLEAR, IDC_WORDS,
    IDC_RATINGS = 140,
    IDC_LABEL_SHOW = 150, IDC_LABEL_FROM, IDC_LABEL_TO, IDC_LABEL_OWNER, IDC_LABEL_TEXT,
};
constexpr UINT WM_APP_SELECTION = WM_APP + 1;
constexpr UINT_PTR kTimerNewer = 1;
constexpr int kTrustWindow = 200;   // provisional: the trust rating covers each candidate's last 200 labelled guesses
constexpr int kTextChars = 32768;

struct App {
    HINSTANCE inst;
    HWND wnd, filter, refresh, from, to, select, status, list;
    HWND owner, play, stop, split, save, identify, notspeech, unclear, words, unidentify, text, ratings, wave;
    bool can_split;                    // the database has voice_splits
    HWND label_show, label_from, label_to, label_owner, label_text;
    HFONT font;
    int dpi;
    sqlite3* db;
    wchar_t db_path[MAX_PATH];
    labels::Clips clips;
    labels::Filter filter_mode;
    bool newest_first;
    int columns;                       // columns currently in the list
    wchar_t names[64][labels::kNameChars];
    int nnames;
    int64_t newer;                     // clips that arrived since the last load
    bool selection_posted;
    int64_t edit_id;                   // the clip whose text is in the editor (0 = none)
    wchar_t message[512];              // the last action's result, shown in the status line
    wchar_t play_message[512];         // why the selected clip did not play, if it did not
};

App app;

int px(int dips) { return MulDiv(dips, app.dpi, 96); }

const wchar_t* short_model(const wchar_t* m) {
    if (labels::same_name(m, labels::kEnrolledModel)) return L"Enrolled";
    if (labels::same_name(m, labels::kLearnedModel)) return L"Learned";
    if (labels::same_name(m, labels::kTrainedModel)) return L"Trained";
    if (labels::same_name(m, labels::kHomeModel)) return L"Home-built";
    if (labels::same_name(m, labels::kLiveModel)) return L"Live tag";
    return m;
}

void trim(wchar_t* s) {
    int n = (int)wcslen(s), a = 0;
    while (a < n && (s[a] == L' ' || s[a] == L'\t')) ++a;
    while (n > a && (s[n - 1] == L' ' || s[n - 1] == L'\t' || s[n - 1] == L'\r' || s[n - 1] == L'\n')) --n;
    if (a) memmove(s, s + a, sizeof(wchar_t) * (n - a));
    s[n - a] = 0;
}

// --- columns and cells ---------------------------------------------------------------------------

int col_owner() { return 3 + app.clips.models; }
int col_text() { return 4 + app.clips.models; }

void add_column(int i, const wchar_t* title, int width, bool right) {
    LVCOLUMNW c = {};
    c.mask = LVCF_TEXT | LVCF_WIDTH | LVCF_FMT;
    c.fmt = right ? LVCFMT_RIGHT : LVCFMT_LEFT;
    c.cx = px(width);
    c.pszText = (wchar_t*)title;
    SendMessageW(app.list, LVM_INSERTCOLUMNW, i, (LPARAM)&c);
}

void build_columns() {
    while (app.columns > 0) SendMessageW(app.list, LVM_DELETECOLUMN, --app.columns, 0);
    add_column(0, app.newest_first ? L"Heard \x25BC" : L"Heard \x25B2", 112, false);
    add_column(1, L"Secs", 44, true);
    add_column(2, L"Score", 44, false);
    for (int m = 0; m < app.clips.models; ++m) add_column(3 + m, short_model(app.clips.model[m]), 104, false);
    add_column(col_owner(), L"Owner", 100, false);
    add_column(col_text(), L"Text", 600, false);
    app.columns = col_text() + 1;
}

void cell(const labels::Row& r, int col, wchar_t* out, int n) {
    out[0] = 0;
    if (col == 0) {
        const wchar_t* h = labels::str(&app.clips, r.heard);
        swprintf(out, n, L"%ls", wcslen(h) > 5 ? h + 5 : h);   // drop the year: 11-26 21:10:05
    } else if (col == 1) {
        swprintf(out, n, L"%.1f", r.duration);
    } else if (col == 2) {
        if (r.score_clip) swprintf(out, n, L"\x2605");
    } else if (col >= 3 && col < col_owner()) {
        int m = col - 3;
        if (r.guess[m] >= 0) swprintf(out, n, L"%ls %.2f", labels::str(&app.clips, r.guess[m]), r.score[m]);
    } else if (col == col_owner()) {
        swprintf(out, n, L"%ls%ls", labels::str(&app.clips, r.owner), r.identified ? L" \x2713" : L"");
    } else if (col == col_text()) {
        const wchar_t* t = labels::str(&app.clips, r.corrected >= 0 ? r.corrected : r.heard_text);
        int i = 0;
        if (r.corrected >= 0 && n > 2) { out[0] = L'\x270E'; out[1] = L' '; i = 2; }   // pencil: text corrected
        if (r.words_unclear && n > i + 20) i += swprintf(out + i, n - i, L"[words unclear] ");
        for (; *t && i < n - 1; ++t) out[i++] = (*t == L'\r' || *t == L'\n') ? L' ' : *t;
        out[i] = 0;
    }
}

// The owner a clip would be identified with if left unchanged: its label, else the enrolled guess
// (capitalised, the way names are offered), else the live tag.
void prefill(const labels::Row& r, wchar_t* out) {
    out[0] = 0;
    const wchar_t* s = r.owner >= 0 ? labels::str(&app.clips, r.owner) : nullptr;
    for (int m = 0; (!s || !s[0]) && m < app.clips.models; ++m)
        if ((labels::same_name(app.clips.model[m], labels::kEnrolledModel) || labels::same_name(app.clips.model[m], labels::kLiveModel)) &&
            r.guess[m] >= 0)
            s = labels::str(&app.clips, r.guess[m]);
    if (!s) return;
    wcsncpy_s(out, labels::kNameChars, s, _TRUNCATE);
    // Snap to the spelling already in use, so "alex" and "Alex" stay one person.
    for (int i = 0; i < app.nnames; ++i)
        if (labels::same_name(app.names[i], out)) { wcsncpy_s(out, labels::kNameChars, app.names[i], _TRUNCATE); return; }
    if (out[0] >= L'a' && out[0] <= L'z') out[0] = (wchar_t)(out[0] - 32);
}

// --- status, names, ratings ----------------------------------------------------------------------

void show_status() {
    int score = 0;
    for (int i = 0; i < app.clips.count; ++i) score += app.clips.rows[i].score_clip;
    wchar_t s[1024];
    int at = swprintf(s, 1024, L"%d clips, %d score clips", app.clips.count, score);
    if (app.newer > 0) at += swprintf(s + at, 1024 - at, L"  \x2022  %lld new: F5", (long long)app.newer);
    if (app.message[0]) at += swprintf(s + at, 1024 - at, L"  \x2022  %ls", app.message);
    if (app.play_message[0]) swprintf(s + at, 1024 - at, L"  \x2022  %ls", app.play_message);
    SetWindowTextW(app.status, s);
}

void fill_names() {
    wchar_t keep[labels::kNameChars];
    GetWindowTextW(app.owner, keep, labels::kNameChars);
    app.nnames = labels::names(app.db, app.names, 64);
    SendMessageW(app.owner, CB_RESETCONTENT, 0, 0);
    for (int i = 0; i < app.nnames; ++i) SendMessageW(app.owner, CB_ADDSTRING, 0, (LPARAM)app.names[i]);
    SetWindowTextW(app.owner, keep);
}

void show_ratings() {
    static wchar_t s[4096];
    int at = swprintf(s, 4096, L"Trust over each one's last %d clips guessed before labelling:", kTrustWindow);
    labels::Rating r[labels::kMaxModels * 2];
    int n = labels::ratings(app.db, kTrustWindow, r, labels::kMaxModels * 2);
    if (n == 0) at += swprintf(s + at, 4096 - at, L"  no guesses yet.");
    for (int i = 0; i < n; ++i) {
        if (r[i].trust.scored == 0)
            at += swprintf(s + at, 4096 - at, L"%ls  %ls: no labelled clips yet", i ? L"  \x2022" : L"", short_model(r[i].model));
        else
            at += swprintf(s + at, 4096 - at, L"%ls  %ls %.0f%% of %d (at least %.0f%%)", i ? L"  \x2022" : L"", short_model(r[i].model),
                           100.0 * r[i].trust.share, r[i].trust.scored, 100.0 * r[i].trust.low);
        if (r[i].abstained) at += swprintf(s + at, 4096 - at, L", no guess on %d", r[i].abstained);
    }
    static labels::Profiles p;
    labels::load_profiles(app.db, labels::kLearnedModel, &p);
    vid_rules rules;
    vid_default_rules(&rules);
    at += swprintf(s + at, 4096 - at, L"\r\nLearned voices:");
    if (p.voices == 0) at += swprintf(s + at, 4096 - at, L"  none yet (each Identified clip teaches one).");
    for (int v = 0; v < p.voices && at < 3900; ++v) {
        const vid_stats& st = p.stats[v];
        at += swprintf(s + at, 4096 - at, L"%ls  %ls %d clip%ls, bar %.2f", v ? L"  \x2022" : L"", p.owner[v], st.count,
                       st.count == 1 ? L"" : L"s", vid_bar(&st, &rules));
        if (st.hit_count >= rules.min_stats)
            at += swprintf(s + at, 4096 - at, L" (own clips %.2f\x00B1%.2f", st.hit_mean, vid_spread(st.hit_m2, st.hit_count));
        else
            at += swprintf(s + at, 4096 - at, L" (too few to measure");
        if (st.miss_count >= rules.min_stats) at += swprintf(s + at, 4096 - at, L", others %.2f)", st.miss_mean);
        else at += swprintf(s + at, 4096 - at, L")");
    }
    swprintf(s + at, 4096 - at, L"  \x2022  Other has no profile: anything below every bar.");
    SetWindowTextW(app.ratings, s);
}

// --- loading -------------------------------------------------------------------------------------

void load(bool keep_position) {
    int top = keep_position ? (int)SendMessageW(app.list, LVM_GETTOPINDEX, 0, 0) : 0;
    int old_models = app.clips.models;
    wchar_t err[512];
    if (!labels::load(app.db, app.filter_mode, app.newest_first, &app.clips, err, 512)) {
        MessageBoxW(app.wnd, err, L"Voice labels", MB_ICONWARNING);
        app.clips.count = 0;
    }
    if (app.columns == 0 || old_models != app.clips.models) build_columns();
    app.newer = 0;
    app.edit_id = 0;
    LVITEMW none = {};
    none.stateMask = LVIS_SELECTED | LVIS_FOCUSED;
    SendMessageW(app.list, LVM_SETITEMSTATE, (WPARAM)-1, (LPARAM)&none);
    SendMessageW(app.list, LVM_SETITEMCOUNT, app.clips.count, LVSICF_NOINVALIDATEALL);
    InvalidateRect(app.list, nullptr, FALSE);
    if (keep_position && top > 0) SendMessageW(app.list, LVM_ENSUREVISIBLE, top, FALSE);
    fill_names();
    show_ratings();
    show_status();
    PostMessageW(app.wnd, WM_APP_SELECTION, 0, 0);
}

int selected_count() { return (int)SendMessageW(app.list, LVM_GETSELECTEDCOUNT, 0, 0); }
int next_selected(int after) { return (int)SendMessageW(app.list, LVM_GETNEXTITEM, after, LVNI_SELECTED); }

void select_only(int index) {
    LVITEMW none = {};
    none.stateMask = LVIS_SELECTED | LVIS_FOCUSED;
    SendMessageW(app.list, LVM_SETITEMSTATE, (WPARAM)-1, (LPARAM)&none);
    if (index < 0 || index >= app.clips.count) return;
    LVITEMW it = {};
    it.state = it.stateMask = LVIS_SELECTED | LVIS_FOCUSED;
    SendMessageW(app.list, LVM_SETITEMSTATE, index, (LPARAM)&it);
    SendMessageW(app.list, LVM_SETSELECTIONMARK, 0, index);
    SendMessageW(app.list, LVM_ENSUREVISIBLE, index, FALSE);
}

// --- playback ------------------------------------------------------------------------------------

void play_row(int index) {
    if (index < 0 || index >= app.clips.count) return;
    const labels::Row& r = app.clips.rows[index];
    // Its own slot on the status line, so playing the next clip never hides the last action's result.
    app.play_message[0] = 0;
    if (r.path < 0) {
        swprintf(app.play_message, 512, L"This clip's audio was deleted after it was learned.");
    } else {
        const wchar_t* path = labels::str(&app.clips, r.path);
        if (GetFileAttributesW(path) == INVALID_FILE_ATTRIBUTES)
            swprintf(app.play_message, 512, L"Audio file missing: %ls", path);
        else if (!PlaySoundW(path, nullptr, SND_FILENAME | SND_ASYNC | SND_NODEFAULT))
            swprintf(app.play_message, 512, L"Could not play %ls", path);
    }
    show_status();
}

// --- the waveform strip: where a clip with two voices in it gets cut --------------------------------
//
// One selected clip's sound. Click: Play starts there (to the end of that part). Double-click: a cut.
// Right-click near a cut: remove it. Split turns the cuts into parts, each a clip of its own.

constexpr UINT_PTR kTimerPlayhead = 2;
constexpr double kRate = 16000.0;
constexpr double kMinPart = 0.2;   // seconds, as labels::split keeps them

struct Wave {
    int16_t* s = nullptr;
    int32_t n = 0;
    int64_t clip_id = 0;
    bool locked = false;            // already split: shown, not cut
    double cuts[labels::kMaxCuts];  // sorted
    int ncuts = 0;
    double marker = -1;             // where Play starts (s); -1 = the start
    bool playing = false;
    ULONGLONG started = 0;
    double from = 0, to = 0;        // what is playing (s)
    wchar_t note[256] = {};         // shown when there is no sound to draw
    uint8_t* buf = nullptr;         // the WAV playing from memory (must outlive the playback)
    int32_t buf_cap = 0;
};
Wave wave;

double wave_seconds() { return wave.n / kRate; }

void wave_refresh() {
    if (app.wave) InvalidateRect(app.wave, nullptr, FALSE);
    if (app.split) EnableWindow(app.split, app.can_split && wave.s && wave.ncuts > 0 && !wave.locked);
}

void stop_playing() {
    PlaySoundW(nullptr, nullptr, 0);
    wave.playing = false;
    KillTimer(app.wnd, kTimerPlayhead);
    wave_refresh();
}

void wave_clear(const wchar_t* note) {
    stop_playing();
    labels::free_wav(wave.s);
    wave.s = nullptr;
    wave.n = 0;
    wave.clip_id = 0;
    wave.locked = false;
    wave.ncuts = 0;
    wave.marker = -1;
    wcsncpy_s(wave.note, note ? note : L"", _TRUNCATE);
    wave_refresh();
}

void wave_load(const labels::Row& r) {
    if (wave.s && wave.clip_id == r.id) return;   // the same clip again: keep its cuts
    wave_clear(L"");
    wave.clip_id = r.id;
    wave.locked = labels::same_name(labels::str(&app.clips, r.owner), labels::kSplit);
    if (r.path < 0) {
        wcsncpy_s(wave.note, L"This clip's audio was deleted after it was learned.", _TRUNCATE);
    } else {
        wchar_t err[512];
        if (!labels::read_wav(labels::str(&app.clips, r.path), &wave.s, &wave.n, err, 512)) wcsncpy_s(wave.note, err, _TRUNCATE);
    }
    wave_refresh();
}

// The part around a time: [start, end).
void part_at(double t, double* start, double* end) {
    *start = 0;
    *end = wave_seconds();
    for (int i = 0; i < wave.ncuts; ++i) {
        if (wave.cuts[i] <= t) *start = wave.cuts[i];
        else { *end = wave.cuts[i]; break; }
    }
}

// Plays from the marker to the end of its part (the whole clip with no marker), from memory.
void play_wave() {
    stop_playing();
    double from = wave.marker >= 0 ? wave.marker : 0, start, to;
    part_at(from, &start, &to);
    if (wave.marker < 0) to = wave_seconds();
    int32_t s0 = (int32_t)(from * kRate), s1 = (int32_t)(to * kRate);
    if (s1 > wave.n) s1 = wave.n;
    if (s1 <= s0) return;
    int32_t bytes = (s1 - s0) * 2, need = 44 + bytes;
    if (need > wave.buf_cap) {
        void* p = wave.buf ? HeapReAlloc(GetProcessHeap(), 0, wave.buf, need) : HeapAlloc(GetProcessHeap(), 0, need);
        if (!p) return;
        wave.buf = (uint8_t*)p;
        wave.buf_cap = need;
    }
    uint8_t* h = wave.buf;
    auto u32 = [&](int at, uint32_t v) { memcpy(h + at, &v, 4); };
    auto u16 = [&](int at, uint16_t v) { memcpy(h + at, &v, 2); };
    memcpy(h, "RIFF", 4); u32(4, 36 + bytes); memcpy(h + 8, "WAVE", 4);
    memcpy(h + 12, "fmt ", 4); u32(16, 16); u16(20, 1); u16(22, 1); u32(24, 16000); u32(28, 32000); u16(32, 2); u16(34, 16);
    memcpy(h + 36, "data", 4); u32(40, (uint32_t)bytes);
    memcpy(h + 44, wave.s + s0, (size_t)bytes);
    app.play_message[0] = 0;
    if (!PlaySoundW((LPCWSTR)wave.buf, nullptr, SND_MEMORY | SND_ASYNC | SND_NODEFAULT)) {
        swprintf(app.play_message, 512, L"Could not play this clip.");
        show_status();
        return;
    }
    wave.playing = true;
    wave.started = GetTickCount64();
    wave.from = from;
    wave.to = to;
    SetTimer(app.wnd, kTimerPlayhead, 40, nullptr);
    show_status();
    wave_refresh();
}

void wave_add_cut(double t) {
    if (wave.locked || wave.ncuts >= labels::kMaxCuts) return;
    if (t < kMinPart || t > wave_seconds() - kMinPart) return;
    for (int i = 0; i < wave.ncuts; ++i)
        if (fabs(wave.cuts[i] - t) < kMinPart) return;
    int j = wave.ncuts++;
    for (; j > 0 && wave.cuts[j - 1] > t; --j) wave.cuts[j] = wave.cuts[j - 1];
    wave.cuts[j] = t;
    swprintf(app.message, 512, L"%d part%ls: Split makes each a clip of its own", wave.ncuts + 1, wave.ncuts ? L"s" : L"");
    show_status();
}

void wave_remove_cut(int x, int width) {
    double dur = wave_seconds();
    int best = -1, bestd = px(6) + 1;
    for (int i = 0; i < wave.ncuts; ++i) {
        int cx = (int)(wave.cuts[i] / dur * width);
        int d = abs(cx - x);
        if (d < bestd) { bestd = d; best = i; }
    }
    if (best < 0) return;
    for (int i = best; i + 1 < wave.ncuts; ++i) wave.cuts[i] = wave.cuts[i + 1];
    --wave.ncuts;
}

void wave_paint(HWND h) {
    PAINTSTRUCT ps;
    HDC dc = BeginPaint(h, &ps);
    RECT rc;
    GetClientRect(h, &rc);
    int W = rc.right, H = rc.bottom;
    HDC mem = CreateCompatibleDC(dc);
    HBITMAP bm = CreateCompatibleBitmap(dc, W > 0 ? W : 1, H > 0 ? H : 1);
    HGDIOBJ old_bm = SelectObject(mem, bm);
    HGDIOBJ old_font = SelectObject(mem, app.font);
    FillRect(mem, &rc, GetSysColorBrush(COLOR_WINDOW));
    SetBkMode(mem, TRANSPARENT);
    SetTextColor(mem, GetSysColor(COLOR_GRAYTEXT));
    if (!wave.s || wave.n == 0 || W <= 0) {
        DrawTextW(mem, wave.note[0] ? wave.note : L"Select one clip to see its sound (and cut it where a second voice starts).", -1, &rc,
                  DT_CENTER | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS);
    } else {
        double dur = wave_seconds();
        auto xof = [&](double t) { return (int)(t / dur * W); };
        // Every other part tinted, so the parts read at a glance.
        HBRUSH tint = CreateSolidBrush(RGB(226, 236, 250));
        for (int i = 0; i <= wave.ncuts; ++i) {
            if (i % 2 == 0) continue;
            RECT p = {xof(wave.cuts[i - 1]), 0, i < wave.ncuts ? xof(wave.cuts[i]) : W, H};
            FillRect(mem, &p, tint);
        }
        DeleteObject(tint);
        // The sound: each column's lowest and highest sample.
        HPEN wpen = CreatePen(PS_SOLID, 1, wave.locked ? RGB(150, 150, 150) : RGB(40, 105, 180));
        HGDIOBJ old_pen = SelectObject(mem, wpen);
        int mid = H / 2;
        double scale = (H / 2 - 2) / 32768.0;
        for (int x = 0; x < W; ++x) {
            int32_t a = (int32_t)((int64_t)x * wave.n / W), b = (int32_t)((int64_t)(x + 1) * wave.n / W);
            if (b <= a) b = a + 1;
            if (b > wave.n) b = wave.n;
            int lo = 0, hi = 0;
            for (int32_t i = a; i < b; ++i) {
                if (wave.s[i] < lo) lo = wave.s[i];
                if (wave.s[i] > hi) hi = wave.s[i];
            }
            MoveToEx(mem, x, mid - (int)(hi * scale), nullptr);
            LineTo(mem, x, mid - (int)(lo * scale) + 1);
        }
        // The cuts, and each part's number.
        HPEN cpen = CreatePen(PS_SOLID, px(2), RGB(200, 70, 0));
        SelectObject(mem, cpen);
        for (int i = 0; i < wave.ncuts; ++i) {
            MoveToEx(mem, xof(wave.cuts[i]), 0, nullptr);
            LineTo(mem, xof(wave.cuts[i]), H);
        }
        SetTextColor(mem, GetSysColor(COLOR_WINDOWTEXT));
        if (wave.ncuts > 0)
            for (int i = 0; i <= wave.ncuts; ++i) {
                wchar_t num[8];
                swprintf(num, 8, L"%d", i + 1);
                TextOutW(mem, (i ? xof(wave.cuts[i - 1]) : 0) + px(4), px(2), num, (int)wcslen(num));
            }
        // Where Play starts, and where it is.
        HPEN mpen = CreatePen(PS_SOLID, 1, RGB(210, 0, 0));
        SelectObject(mem, mpen);
        if (wave.marker >= 0) {
            MoveToEx(mem, xof(wave.marker), 0, nullptr);
            LineTo(mem, xof(wave.marker), H);
        }
        HPEN ppen = CreatePen(PS_SOLID, px(2), RGB(0, 150, 60));
        SelectObject(mem, ppen);
        if (wave.playing) {
            double t = wave.from + (GetTickCount64() - wave.started) / 1000.0;
            if (t < wave.to) {
                MoveToEx(mem, xof(t), 0, nullptr);
                LineTo(mem, xof(t), H);
            }
        }
        SelectObject(mem, old_pen);
        DeleteObject(wpen);
        DeleteObject(cpen);
        DeleteObject(mpen);
        DeleteObject(ppen);
        SetTextColor(mem, GetSysColor(COLOR_GRAYTEXT));
        wchar_t s[160];
        if (wave.locked) swprintf(s, 160, L"%.1f s \x2022 split into parts: Un-identify undoes the split", dur);
        else if (wave.marker >= 0) swprintf(s, 160, L"%.1f s \x2022 Play from %.2f s", dur, wave.marker);
        else swprintf(s, 160, L"%.1f s \x2022 click: play from there \x2022 double-click: cut \x2022 right-click a cut: remove", dur);
        RECT t = {px(4), 0, W - px(4), H - px(2)};
        DrawTextW(mem, s, -1, &t, DT_RIGHT | DT_BOTTOM | DT_SINGLELINE | DT_END_ELLIPSIS);
    }
    BitBlt(dc, 0, 0, W, H, mem, 0, 0, SRCCOPY);
    SelectObject(mem, old_font);
    SelectObject(mem, old_bm);
    DeleteObject(bm);
    DeleteDC(mem);
    EndPaint(h, &ps);
}

LRESULT CALLBACK wave_proc(HWND h, UINT msg, WPARAM wp, LPARAM lp) {
    RECT rc;
    GetClientRect(h, &rc);
    int x = GET_X_LPARAM(lp);
    double t = rc.right > 0 ? (double)x / rc.right * wave_seconds() : 0;
    switch (msg) {
    case WM_PAINT:
        wave_paint(h);
        return 0;
    case WM_ERASEBKGND:
        return 1;
    case WM_LBUTTONDOWN:
        if (wave.s) {
            wave.marker = t < 0 ? 0 : t;
            wave_refresh();
        }
        return 0;
    case WM_LBUTTONDBLCLK:
        if (wave.s) {
            wave_add_cut(t);
            wave_refresh();
        }
        return 0;
    case WM_RBUTTONDOWN:
        if (wave.s && !wave.locked) {
            wave_remove_cut(x, rc.right);
            wave_refresh();
        }
        return 0;
    }
    return DefWindowProcW(h, msg, wp, lp);
}

// --- the editor ----------------------------------------------------------------------------------

void set_editor_text(const wchar_t* t) {
    static wchar_t buf[kTextChars];
    int i = 0;
    for (; *t && i < kTextChars - 2; ++t) {
        if (*t == L'\n' && (i == 0 || buf[i - 1] != L'\r')) buf[i++] = L'\r';
        buf[i++] = *t;
    }
    buf[i] = 0;
    SetWindowTextW(app.text, buf);
    SendMessageW(app.text, EM_SETMODIFY, FALSE, 0);
}

// The editor's text with \r\n folded to \n, trimmed.
void editor_text(wchar_t* out, int n) {
    static wchar_t raw[kTextChars];
    GetWindowTextW(app.text, raw, kTextChars);
    int j = 0;
    for (int i = 0; raw[i] && j < n - 1; ++i)
        if (raw[i] != L'\r') out[j++] = raw[i];
    out[j] = 0;
    trim(out);
}

int row_of(int64_t id) {
    for (int i = 0; i < app.clips.count; ++i)
        if (app.clips.rows[i].id == id) return i;
    return -1;
}

// A text edit is never lost: leaving a clip whose text was changed saves the text (only the text).
void keep_edited_text() {
    if (!app.edit_id || !SendMessageW(app.text, EM_GETMODIFY, 0, 0)) return;
    static wchar_t t[kTextChars];
    editor_text(t, kTextChars);
    labels::Change ch = {app.edit_id, nullptr, t};
    labels::Outcome o;
    wchar_t err[512];
    if (labels::apply(app.db, labels::kSave, &ch, 1, &o, err, 512)) {
        int i = row_of(app.edit_id);
        if (i >= 0) {
            labels::Row& r = app.clips.rows[i];
            r.corrected = wcscmp(t, labels::str(&app.clips, r.heard_text)) == 0 ? -1 : labels::intern(&app.clips, t);
            SendMessageW(app.list, LVM_REDRAWITEMS, i, i);
        }
        swprintf(app.message, 512, L"Kept your text edit (not identified yet).");
    } else {
        swprintf(app.message, 512, L"Your text edit was not saved: %ls", err);
    }
    SendMessageW(app.text, EM_SETMODIFY, FALSE, 0);
    app.edit_id = 0;
}

void update_editor() {
    app.selection_posted = false;
    app.play_message[0] = 0;   // it was about the clip selected before
    keep_edited_text();
    int n = selected_count();
    int first = next_selected(-1);
    bool any_identified = false;
    for (int i = first; i >= 0; i = next_selected(i)) any_identified = any_identified || app.clips.rows[i].identified;
    EnableWindow(app.owner, n > 0);
    EnableWindow(app.play, n == 1);
    EnableWindow(app.save, n > 0);
    EnableWindow(app.identify, n > 0);
    EnableWindow(app.notspeech, n > 0);
    EnableWindow(app.unclear, n > 0);
    EnableWindow(app.words, n > 0);
    EnableWindow(app.unidentify, any_identified);
    EnableWindow(app.text, n == 1);
    if (n == 1) {
        const labels::Row& r = app.clips.rows[first];
        wchar_t o[labels::kNameChars];
        prefill(r, o);
        SetWindowTextW(app.owner, o);
        set_editor_text(labels::str(&app.clips, r.corrected >= 0 ? r.corrected : r.heard_text));
        app.edit_id = r.id;
        wave_load(r);
    } else {
        wave_clear(n > 1 ? L"Select one clip to see its sound and cut it." : nullptr);
        SetWindowTextW(app.owner, L"");
        wchar_t t[128];
        if (n > 1) swprintf(t, 128, L"(%d clips selected: each keeps its own text)", n);
        else t[0] = 0;
        set_editor_text(t);
        app.edit_id = 0;
    }
    SendMessageW(app.owner, CB_SETCUEBANNER, 0, (LPARAM)(n > 1 ? L"empty = each clip's own guess" : L"whose voice?"));
    wchar_t title[64];
    swprintf(title, 64, n > 1 ? L"Owner of all %d" : L"Owner", n);
    SetWindowTextW(app.label_owner, title);
    show_status();
}

// The owner box's name, snapped to a spelling already in use.
void owner_text(wchar_t* out) {
    GetWindowTextW(app.owner, out, labels::kNameChars);
    trim(out);
    for (int i = 0; i < app.nnames; ++i)
        if (labels::same_name(app.names[i], out)) { wcsncpy_s(out, labels::kNameChars, app.names[i], _TRUNCATE); return; }
}

// `forced` (Not speech, Unclear) identifies every selected clip with that owner, whatever the owner box says.
// `words_unclear` (Words unclear) marks the words as not known: the voice is, the text is never taken as checked.
void act(labels::Action action, const wchar_t* forced = nullptr, bool words_unclear = false) {
    int n = selected_count();
    if (n <= 0) return;
    if (action != labels::kSave) app.edit_id = 0;   // the editor's text goes in with this action itself
    labels::Change* ch = (labels::Change*)HeapAlloc(GetProcessHeap(), 0, sizeof(labels::Change) * n);
    wchar_t(*own)[labels::kNameChars] = (wchar_t(*)[labels::kNameChars])HeapAlloc(GetProcessHeap(), 0, sizeof(wchar_t) * labels::kNameChars * n);
    int* rows = (int*)HeapAlloc(GetProcessHeap(), 0, sizeof(int) * n);
    static wchar_t text[kTextChars];
    if (!ch || !own || !rows) return;
    wchar_t typed[labels::kNameChars];
    if (forced) wcsncpy_s(typed, labels::kNameChars, forced, _TRUNCATE);
    else owner_text(typed);
    int k = 0;
    for (int i = next_selected(-1); i >= 0 && k < n; i = next_selected(i)) {
        const labels::Row& r = app.clips.rows[i];
        rows[k] = i;
        ch[k].id = r.id;
        ch[k].text = nullptr;
        ch[k].owner = nullptr;
        ch[k].words_unclear = words_unclear;
        if (action != labels::kUnidentify) {
            if (typed[0]) wcsncpy_s(own[k], labels::kNameChars, typed, _TRUNCATE);
            else prefill(r, own[k]);
            ch[k].owner = own[k];
        }
        ++k;
    }
    if (n == 1 && action != labels::kUnidentify) {
        editor_text(text, kTextChars);
        ch[0].text = text;
        if (!typed[0]) {
            MessageBoxW(app.wnd, L"Type or choose whose voice this is first.", L"Voice labels", MB_ICONINFORMATION);
            HeapFree(GetProcessHeap(), 0, ch); HeapFree(GetProcessHeap(), 0, own); HeapFree(GetProcessHeap(), 0, rows);
            return;
        }
    }
    // A split clip: only Un-identify reaches it, and that undoes the split (its parts and their labels go).
    int splits = 0;
    for (int j = 0; j < k; ++j)
        if (labels::same_name(labels::str(&app.clips, app.clips.rows[rows[j]].owner), labels::kSplit)) ++splits;
    if (splits && action != labels::kUnidentify) {
        int w = 0;
        for (int j = 0; j < k; ++j)
            if (!labels::same_name(labels::str(&app.clips, app.clips.rows[rows[j]].owner), labels::kSplit)) {
                rows[w] = rows[j];
                ch[w] = ch[j];
                ++w;
            }
        k = w;
        swprintf(app.message, 512, L"Left %d split clip%ls alone (its parts are labelled instead).", splits, splits == 1 ? L"" : L"s");
        show_status();
        if (k == 0) {
            HeapFree(GetProcessHeap(), 0, ch); HeapFree(GetProcessHeap(), 0, own); HeapFree(GetProcessHeap(), 0, rows);
            return;
        }
    }
    if (splits && action == labels::kUnidentify &&
        MessageBoxW(app.wnd, L"Un-identifying a split clip undoes the split: its parts, their labels and their audio files are deleted, "
                             L"and the clip is open again as it was heard. Go ahead?",
                    L"Voice labels", MB_ICONQUESTION | MB_OKCANCEL) != IDOK) {
        HeapFree(GetProcessHeap(), 0, ch); HeapFree(GetProcessHeap(), 0, own); HeapFree(GetProcessHeap(), 0, rows);
        return;
    }
    labels::Outcome o;
    wchar_t err[512];
    if (!labels::apply(app.db, action, ch, k, &o, err, 512)) {
        MessageBoxW(app.wnd, err, L"Voice labels", MB_ICONWARNING);
    } else if (splits && action == labels::kUnidentify) {
        // Rows came and went: read the list again.
        swprintf(app.message, 512, L"Un-identified %d clip%ls (split undone)%ls", o.changed, o.changed == 1 ? L"" : L"s",
                 o.rebuilt ? L", learned voices rebuilt" : L"");
        wave_clear(nullptr);
        load(true);
    } else {
        // Bring the rows in memory up to date; drop the ones this view no longer shows.
        bool drop = (action == labels::kIdentify && (app.filter_mode == labels::kOpen || app.filter_mode == labels::kOpenScore)) ||
                    (action == labels::kUnidentify && app.filter_mode == labels::kIdentified);
        int lowest = app.clips.count;
        for (int j = 0; j < k; ++j) {
            labels::Row& r = app.clips.rows[rows[j]];
            if (rows[j] < lowest) lowest = rows[j];
            if (action == labels::kUnidentify) {
                r.identified = 0;
                r.words_unclear = 0;
            } else {
                if (ch[j].owner && ch[j].owner[0]) r.owner = labels::intern(&app.clips, ch[j].owner);
                if (action == labels::kIdentify && r.owner >= 0) r.identified = 1;
                if (ch[j].words_unclear && r.owner >= 0) r.words_unclear = 1;
                if (ch[j].text) {
                    const wchar_t* before = labels::str(&app.clips, r.corrected >= 0 ? r.corrected : r.heard_text);
                    if (!ch[j].words_unclear && wcscmp(ch[j].text, before) != 0) r.words_unclear = 0;
                    r.corrected = wcscmp(ch[j].text, labels::str(&app.clips, r.heard_text)) == 0 ? -1 : labels::intern(&app.clips, ch[j].text);
                }
            }
            if (drop) r.id = -r.id;   // marked for removal
        }
        if (drop) {
            int w = 0;
            for (int i = 0; i < app.clips.count; ++i)
                if (app.clips.rows[i].id > 0) app.clips.rows[w++] = app.clips.rows[i];
            app.clips.count = w;
        }
        app.edit_id = 0;
        SendMessageW(app.text, EM_SETMODIFY, FALSE, 0);
        SendMessageW(app.list, LVM_SETITEMCOUNT, app.clips.count, LVSICF_NOSCROLL);
        InvalidateRect(app.list, nullptr, FALSE);
        const wchar_t* verb = forced && labels::same_name(forced, labels::kUnclear) ? L"Marked unclear:"
                              : forced                                           ? L"Marked not speech:"
                              : words_unclear                                    ? L"Identified (words unclear)"
                              : action == labels::kIdentify                      ? L"Identified"
                              : action == labels::kSave                          ? L"Saved"
                                                                                 : L"Un-identified";
        int at = swprintf(app.message, 512, L"%ls %d clip%ls", verb, o.changed, o.changed == 1 ? L"" : L"s");
        if (o.skipped) at += swprintf(app.message + at, 512 - at, L", skipped %d (no owner)", o.skipped);
        if (o.learned) at += swprintf(app.message + at, 512 - at, L", learned %d", o.learned);
        if (o.rebuilt) swprintf(app.message + at, 512 - at, L", learned voices rebuilt");
        fill_names();
        show_ratings();
        if (drop) select_only(lowest < app.clips.count ? lowest : app.clips.count - 1);
        else PostMessageW(app.wnd, WM_APP_SELECTION, 0, 0);
        show_status();
    }
    HeapFree(GetProcessHeap(), 0, ch);
    HeapFree(GetProcessHeap(), 0, own);
    HeapFree(GetProcessHeap(), 0, rows);
}

// The listener's describer gives new parts their voiceprints and guesses (this window holds no speaker model):
// Listener.exe clip-prints, beside this exe. Returns its exit code, or -1 when it could not run.
int describe_parts(const int64_t* parts, int n) {
    wchar_t exe[MAX_PATH];
    GetModuleFileNameW(nullptr, exe, MAX_PATH);
    wchar_t* slash = wcsrchr(exe, L'\\');
    if (!slash) return -1;
    wcscpy_s(slash + 1, MAX_PATH - (slash + 1 - exe), L"Listener.exe");
    if (GetFileAttributesW(exe) == INVALID_FILE_ATTRIBUTES) return -1;
    static wchar_t cmd[8192];
    int at = swprintf(cmd, 8192, L"\"%ls\" clip-prints \"%ls\"", exe, app.db_path);
    for (int i = 0; i < n && at < 8100; ++i) at += swprintf(cmd + at, 8192 - at, L" %lld", (long long)parts[i]);
    STARTUPINFOW si = {sizeof(si)};
    PROCESS_INFORMATION pi = {};
    if (!CreateProcessW(nullptr, cmd, nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr, nullptr, &si, &pi)) return -1;
    HCURSOR was = SetCursor(LoadCursorW(nullptr, (LPCWSTR)IDC_WAIT));
    DWORD code = (DWORD)-1;
    if (WaitForSingleObject(pi.hProcess, 120000) == WAIT_OBJECT_0) GetExitCodeProcess(pi.hProcess, &code);
    SetCursor(was);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return (int)code;
}

void do_split() {
    if (selected_count() != 1 || !wave.s || wave.ncuts == 0 || wave.locked) return;
    int i = next_selected(-1);
    if (app.clips.rows[i].id != wave.clip_id) return;
    keep_edited_text();
    stop_playing();
    int64_t parts[labels::kMaxCuts + 1];
    int32_t np = 0;
    labels::Outcome o;
    wchar_t err[512];
    if (!labels::split(app.db, wave.clip_id, wave.cuts, wave.ncuts, parts, &np, &o, err, 512)) {
        MessageBoxW(app.wnd, err, L"Voice labels", MB_ICONWARNING);
        return;
    }
    swprintf(app.message, 512, L"Fingerprinting %d parts\x2026", np);
    show_status();
    UpdateWindow(app.status);
    int code = describe_parts(parts, np);
    wave_clear(nullptr);
    load(true);
    int printed = 0;
    for (int p = 0; p < np; ++p) {
        int r = row_of(parts[p]);
        if (r >= 0 && app.clips.rows[r].has_print) ++printed;
    }
    int at = swprintf(app.message, 512, L"Split into %d parts%ls; %d with a voiceprint", np, o.rebuilt ? L" (learned voices rebuilt)" : L"", printed);
    if (code == -1) swprintf(app.message + at, 512 - at, L" (no Listener.exe beside this window to make them)");
    else if (code != 0) swprintf(app.message + at, 512 - at, L" (Listener.exe clip-prints failed: exit %d)", code);
    else if (printed < np) swprintf(app.message + at, 512 - at, L" (parts under 1 s get none)");
    select_only(row_of(parts[0]));
    show_status();
}

// --- selecting a time range ----------------------------------------------------------------------

// "21:10", "21:10:30" or "2026-11-26 21:10[:30]" -> 'YYYY-MM-DD HH:MM:SS'. A bare time takes `date`.
bool parse_bound(const wchar_t* in, const wchar_t* date, bool upper, wchar_t out[20]) {
    wchar_t s[64];
    wcsncpy_s(s, in, _TRUNCATE);
    trim(s);
    const wchar_t* d = date;
    const wchar_t* t = s;
    wchar_t day[11];
    if (wcslen(s) >= 10 && s[4] == L'-' && s[7] == L'-') {
        wcsncpy_s(day, s, 10);
        d = day;
        t = s + 10;
        while (*t == L' ' || *t == L'T') ++t;
    }
    int h = -1, m = -1, sec = -1;
    int got = swscanf_s(t, L"%d:%d:%d", &h, &m, &sec);
    if (got < 2 || h < 0 || h > 23 || m < 0 || m > 59 || (got == 3 && (sec < 0 || sec > 59))) return false;
    if (got < 3) sec = upper ? 59 : 0;
    swprintf(out, 20, L"%.10ls %02d:%02d:%02d", d, h, m, sec);
    return true;
}

void select_range() {
    if (app.clips.count == 0) return;
    int anchor = (int)SendMessageW(app.list, LVM_GETNEXTITEM, (WPARAM)-1, LVNI_FOCUSED);
    if (anchor < 0) anchor = 0;
    wchar_t date[11];
    wcsncpy_s(date, labels::str(&app.clips, app.clips.rows[anchor].heard), 10);
    wchar_t a[64], b[64], from[20], to[20];
    GetWindowTextW(app.from, a, 64);
    GetWindowTextW(app.to, b, 64);
    if (!parse_bound(a, date, false, from) || !parse_bound(b, date, true, to)) {
        MessageBoxW(app.wnd, L"From and To take a time like 21:10 or 21:10:30, or a date and time like 2026-11-26 21:10. "
                             L"A bare time is on the day of the clip in focus.", L"Voice labels", MB_ICONINFORMATION);
        return;
    }
    if (wcscmp(from, to) > 0) {
        MessageBoxW(app.wnd, L"From is after To.", L"Voice labels", MB_ICONINFORMATION);
        return;
    }
    keep_edited_text();
    LVITEMW none = {};
    none.stateMask = LVIS_SELECTED;
    SendMessageW(app.list, LVM_SETITEMSTATE, (WPARAM)-1, (LPARAM)&none);
    int n = 0, firstIdx = -1;
    LVITEMW sel = {};
    sel.state = sel.stateMask = LVIS_SELECTED;
    for (int i = 0; i < app.clips.count; ++i) {
        const wchar_t* h = labels::str(&app.clips, app.clips.rows[i].heard);
        if (wcscmp(h, from) < 0 || wcscmp(h, to) > 0) continue;
        SendMessageW(app.list, LVM_SETITEMSTATE, i, (LPARAM)&sel);
        if (firstIdx < 0) firstIdx = i;
        ++n;
    }
    if (firstIdx >= 0) SendMessageW(app.list, LVM_ENSUREVISIBLE, firstIdx, FALSE);
    swprintf(app.message, 512, L"Selected %d clip%ls from %ls to %ls", n, n == 1 ? L"" : L"s", from, to);
    show_status();
    SetFocus(app.owner);
}

// --- layout --------------------------------------------------------------------------------------

void apply_font() {
    if (app.font) DeleteObject(app.font);
    NONCLIENTMETRICSW m = {};
    m.cbSize = sizeof(m);
    SystemParametersInfoForDpi(SPI_GETNONCLIENTMETRICS, sizeof(m), &m, 0, app.dpi);
    app.font = CreateFontIndirectW(&m.lfMessageFont);
    for (HWND c = GetWindow(app.wnd, GW_CHILD); c; c = GetWindow(c, GW_HWNDNEXT)) SendMessageW(c, WM_SETFONT, (WPARAM)app.font, TRUE);
}

void layout() {
    RECT rc;
    GetClientRect(app.wnd, &rc);
    int W = rc.right, H = rc.bottom;
    int m = px(8), h = px(24), g = px(6);
    int x = m, y = m;
    auto put = [&](HWND w, int width, int height = 0) {
        MoveWindow(w, x, y, width, height ? height : h, TRUE);
        x += width + g;
    };
    // Combo boxes take their dropped-down height.
    put(app.label_show, px(36));
    MoveWindow(app.filter, x, y, px(190), px(160), TRUE); x += px(190) + g;
    put(app.refresh, px(70));
    x += g;
    put(app.label_from, px(34));
    put(app.from, px(118));
    put(app.label_to, px(20));
    put(app.to, px(118));
    put(app.select, px(96));
    put(app.status, W - x - m > 0 ? W - x - m : 1);

    int wave_h = px(64);
    int bottom = wave_h + g + px(24) + g + px(72) + g + px(40) + m;
    int list_top = y + h + g;
    MoveWindow(app.list, m, list_top, W - 2 * m, H - list_top - bottom - g, TRUE);

    y = H - bottom;
    MoveWindow(app.wave, m, y, W - 2 * m, wave_h, TRUE);
    y += wave_h + g;
    x = m;
    put(app.label_owner, px(80));
    MoveWindow(app.owner, x, y, px(180), px(220), TRUE); x += px(180) + g;
    put(app.play, px(56));
    put(app.stop, px(56));
    put(app.split, px(64));
    x += g;
    put(app.save, px(64));
    put(app.identify, px(92));
    put(app.notspeech, px(92));
    put(app.unclear, px(72));
    put(app.words, px(108));
    put(app.unidentify, px(92));
    y += h + g;
    x = m;
    put(app.label_text, px(80));
    MoveWindow(app.text, x, y, W - x - m, px(72), TRUE);
    y += px(72) + g;
    MoveWindow(app.ratings, m, y, W - 2 * m, px(40), TRUE);
}

HWND make(const wchar_t* cls, const wchar_t* text, DWORD style, int id, DWORD ex = 0) {
    return CreateWindowExW(ex, cls, text, WS_CHILD | WS_VISIBLE | style, 0, 0, 10, 10, app.wnd, (HMENU)(INT_PTR)id, app.inst, nullptr);
}

void create_controls() {
    app.label_show = make(L"STATIC", L"Show", SS_CENTERIMAGE, IDC_LABEL_SHOW);
    app.filter = make(WC_COMBOBOXW, L"", CBS_DROPDOWNLIST | WS_TABSTOP | WS_VSCROLL, IDC_FILTER);
    const wchar_t* filters[4] = {L"Not identified", L"Not identified, score clips", L"Identified", L"All clips"};
    for (int i = 0; i < 4; ++i) SendMessageW(app.filter, CB_ADDSTRING, 0, (LPARAM)filters[i]);
    SendMessageW(app.filter, CB_SETCURSEL, 0, 0);
    app.refresh = make(L"BUTTON", L"Refresh", BS_PUSHBUTTON | WS_TABSTOP, IDC_REFRESH);
    app.label_from = make(L"STATIC", L"From", SS_CENTERIMAGE | SS_RIGHT, IDC_LABEL_FROM);
    app.from = make(L"EDIT", L"", ES_AUTOHSCROLL | WS_TABSTOP, IDC_FROM, WS_EX_CLIENTEDGE);
    app.label_to = make(L"STATIC", L"To", SS_CENTERIMAGE | SS_RIGHT, IDC_LABEL_TO);
    app.to = make(L"EDIT", L"", ES_AUTOHSCROLL | WS_TABSTOP, IDC_TO, WS_EX_CLIENTEDGE);
    SendMessageW(app.from, EM_SETCUEBANNER, TRUE, (LPARAM)L"21:10");
    SendMessageW(app.to, EM_SETCUEBANNER, TRUE, (LPARAM)L"22:11");
    app.select = make(L"BUTTON", L"Select range", BS_PUSHBUTTON | WS_TABSTOP, IDC_SELECT);
    app.status = make(L"STATIC", L"", SS_CENTERIMAGE | SS_ENDELLIPSIS, IDC_STATUS);

    app.list = make(WC_LISTVIEWW, L"", LVS_REPORT | LVS_OWNERDATA | LVS_SHOWSELALWAYS | WS_TABSTOP, IDC_LIST, WS_EX_CLIENTEDGE);
    SendMessageW(app.list, LVM_SETEXTENDEDLISTVIEWSTYLE, 0, LVS_EX_FULLROWSELECT | LVS_EX_DOUBLEBUFFER | LVS_EX_LABELTIP);

    app.label_owner = make(L"STATIC", L"Owner", SS_CENTERIMAGE, IDC_LABEL_OWNER);
    app.owner = make(WC_COMBOBOXW, L"", CBS_DROPDOWN | CBS_AUTOHSCROLL | WS_TABSTOP | WS_VSCROLL, IDC_OWNER);
    app.play = make(L"BUTTON", L"\x25B6 Play", BS_PUSHBUTTON | WS_TABSTOP, IDC_PLAY);
    app.stop = make(L"BUTTON", L"\x25A0 Stop", BS_PUSHBUTTON | WS_TABSTOP, IDC_STOP);
    app.split = make(L"BUTTON", L"\x2702 Split", BS_PUSHBUTTON | WS_TABSTOP | WS_DISABLED, IDC_SPLIT);
    app.wave = make(L"VoiceWave", L"", 0, IDC_WAVE, WS_EX_CLIENTEDGE);
    app.save = make(L"BUTTON", L"Save", BS_PUSHBUTTON | WS_TABSTOP, IDC_SAVE);
    app.identify = make(L"BUTTON", L"Identified \x2713", BS_PUSHBUTTON | WS_TABSTOP, IDC_IDENTIFY);
    app.notspeech = make(L"BUTTON", L"Not speech", BS_PUSHBUTTON | WS_TABSTOP, IDC_NOTSPEECH);
    app.unclear = make(L"BUTTON", L"Unclear", BS_PUSHBUTTON | WS_TABSTOP, IDC_UNCLEAR);
    app.words = make(L"BUTTON", L"Words unclear", BS_PUSHBUTTON | WS_TABSTOP, IDC_WORDS);
    app.unidentify = make(L"BUTTON", L"Un-identify", BS_PUSHBUTTON | WS_TABSTOP, IDC_UNIDENTIFY);
    app.label_text = make(L"STATIC", L"Text", 0, IDC_LABEL_TEXT);
    app.text = make(L"EDIT", L"", ES_MULTILINE | ES_WANTRETURN | ES_AUTOVSCROLL | WS_VSCROLL | WS_TABSTOP, IDC_TEXT, WS_EX_CLIENTEDGE);
    app.ratings = make(L"STATIC", L"", SS_LEFT | SS_NOPREFIX, IDC_RATINGS);
    apply_font();
}

LRESULT CALLBACK wnd_proc(HWND w, UINT msg, WPARAM wp, LPARAM lp) {
    switch (msg) {
    case WM_CREATE:
        app.wnd = w;
        app.dpi = (int)GetDpiForWindow(w);
        create_controls();
        return 0;
    case WM_SIZE:
        layout();
        return 0;
    case WM_DPICHANGED: {
        app.dpi = HIWORD(wp);
        const RECT* r = (const RECT*)lp;
        apply_font();
        SetWindowPos(w, nullptr, r->left, r->top, r->right - r->left, r->bottom - r->top, SWP_NOZORDER | SWP_NOACTIVATE);
        build_columns();
        layout();
        return 0;
    }
    case WM_GETMINMAXINFO:
        ((MINMAXINFO*)lp)->ptMinTrackSize = {px(1060), px(420)};
        return 0;
    case WM_TIMER:
        if (wp == kTimerNewer && app.db) {
            int64_t n = labels::count_newer(app.db, app.clips.max_id);
            if (n != app.newer) { app.newer = n; show_status(); }
        } else if (wp == kTimerPlayhead) {
            if (wave.playing && wave.from + (GetTickCount64() - wave.started) / 1000.0 > wave.to + 0.1) {
                wave.playing = false;
                KillTimer(w, kTimerPlayhead);
            }
            wave_refresh();
        }
        return 0;
    case WM_APP_SELECTION:
        update_editor();
        return 0;
    case WM_NOTIFY: {
        NMHDR* h = (NMHDR*)lp;
        if (h->idFrom != IDC_LIST) break;
        if (h->code == LVN_GETDISPINFOW) {
            NMLVDISPINFOW* di = (NMLVDISPINFOW*)lp;
            if ((di->item.mask & LVIF_TEXT) && di->item.iItem >= 0 && di->item.iItem < app.clips.count)
                cell(app.clips.rows[di->item.iItem], di->item.iSubItem, di->item.pszText, di->item.cchTextMax);
        } else if (h->code == LVN_ITEMCHANGED || h->code == LVN_ODSTATECHANGED) {
            bool sel = true;
            if (h->code == LVN_ITEMCHANGED) {
                NMLISTVIEW* lv = (NMLISTVIEW*)lp;
                sel = (lv->uChanged & LVIF_STATE) && ((lv->uOldState ^ lv->uNewState) & LVIS_SELECTED);
            }
            if (sel && !app.selection_posted) {
                app.selection_posted = true;
                PostMessageW(w, WM_APP_SELECTION, 0, 0);
            }
        } else if (h->code == LVN_COLUMNCLICK && ((NMLISTVIEW*)lp)->iSubItem == 0) {
            keep_edited_text();
            app.newest_first = !app.newest_first;
            build_columns();
            load(false);
        }
        return 0;
    }
    case WM_COMMAND: {
        int id = LOWORD(wp), code = HIWORD(wp);
        switch (id) {
        case IDC_FILTER:
            if (code == CBN_SELCHANGE) {
                keep_edited_text();
                app.filter_mode = (labels::Filter)SendMessageW(app.filter, CB_GETCURSEL, 0, 0);
                load(false);
            }
            break;
        case IDC_REFRESH:
            keep_edited_text();
            app.message[0] = 0;
            load(true);
            break;
        case IDC_SELECT: select_range(); break;
        case IDC_PLAY:
            if (selected_count() == 1) {
                int i = next_selected(-1);
                if (wave.s && wave.clip_id == app.clips.rows[i].id) play_wave();
                else play_row(i);   // reports why there is no sound
            }
            break;
        case IDC_STOP: stop_playing(); break;
        case IDC_SPLIT: do_split(); break;
        case IDC_SAVE: act(labels::kSave); break;
        case IDC_IDENTIFY: act(labels::kIdentify); break;
        case IDC_UNIDENTIFY: act(labels::kUnidentify); break;
        case IDC_NOTSPEECH: act(labels::kIdentify, labels::kNotSpeech); break;
        case IDC_UNCLEAR: act(labels::kIdentify, labels::kUnclear); break;
        case IDC_WORDS: act(labels::kIdentify, nullptr, true); break;
        }
        return 0;
    }
    case WM_CLOSE:
        keep_edited_text();
        DestroyWindow(w);
        return 0;
    case WM_DESTROY:
        wave_clear(nullptr);
        PostQuitMessage(0);
        return 0;
    }
    return DefWindowProcW(w, msg, wp, lp);
}

// --- finding the database ------------------------------------------------------------------------

// The "Database" string value of listener.json, unescaped. A small reader for one key, not a JSON parser.
bool listener_db(const wchar_t* json_path, wchar_t* out, int n) {
    HANDLE f = CreateFileW(json_path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, 0, nullptr);
    if (f == INVALID_HANDLE_VALUE) return false;
    static char bytes[1 << 16];
    DWORD got = 0;
    BOOL ok = ReadFile(f, bytes, sizeof(bytes) - 1, &got, nullptr);
    CloseHandle(f);
    if (!ok) return false;
    bytes[got] = 0;
    static wchar_t text[1 << 16];
    int len = MultiByteToWideChar(CP_UTF8, 0, bytes, (int)got, text, (1 << 16) - 1);
    text[len] = 0;
    const wchar_t* p = wcsstr(text, L"\"Database\"");
    if (!p) return false;
    p += 10;
    while (*p == L' ' || *p == L'\t' || *p == L'\r' || *p == L'\n') ++p;
    if (*p++ != L':') return false;
    while (*p == L' ' || *p == L'\t' || *p == L'\r' || *p == L'\n') ++p;
    if (*p++ != L'"') return false;
    int i = 0;
    for (; *p && *p != L'"' && i < n - 1; ++p) {
        if (*p == L'\\' && p[1]) ++p;
        out[i++] = *p;
    }
    out[i] = 0;
    return i > 0;
}

void find_db(int argc, wchar_t** argv) {
    for (int i = 1; i + 1 < argc; ++i)
        if (wcscmp(argv[i], L"--db") == 0) { wcsncpy_s(app.db_path, argv[i + 1], _TRUNCATE); return; }
    if (GetEnvironmentVariableW(L"CLAUDE_MEMORY_DB", app.db_path, MAX_PATH) > 0) return;
    wchar_t exe[MAX_PATH];
    GetModuleFileNameW(nullptr, exe, MAX_PATH);
    // <root>\bin\VoiceLabeller.exe -> <root>\listener.json
    for (int up = 0; up < 2; ++up) {
        wchar_t* slash = wcsrchr(exe, L'\\');
        if (slash) *slash = 0;
    }
    wchar_t json[MAX_PATH];
    swprintf(json, MAX_PATH, L"%ls\\listener.json", exe);
    if (listener_db(json, app.db_path, MAX_PATH)) return;
    wchar_t home[MAX_PATH];
    if (GetEnvironmentVariableW(L"USERPROFILE", home, MAX_PATH) > 0) swprintf(app.db_path, MAX_PATH, L"%ls\\.claude\\claude_memory.db", home);
}

}  // namespace

int WINAPI wWinMain(HINSTANCE inst, HINSTANCE, PWSTR, int show) {
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    INITCOMMONCONTROLSEX icc = {sizeof(icc), ICC_LISTVIEW_CLASSES | ICC_STANDARD_CLASSES};
    InitCommonControlsEx(&icc);
    app.inst = inst;
    app.newest_first = true;
    labels::clips_init(&app.clips);

    int argc = 0;
    wchar_t** argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    find_db(argc, argv);
    wchar_t err[1024];
    if (!labels::open(app.db_path, &app.db, err, 1024)) {
        MessageBoxW(nullptr, err, L"Voice labels", MB_ICONERROR);
        return 1;
    }

    WNDCLASSEXW wc = {sizeof(wc)};
    wc.lpfnWndProc = wnd_proc;
    wc.hInstance = inst;
    wc.hCursor = LoadCursorW(nullptr, (LPCWSTR)IDC_ARROW);
    wc.hbrBackground = (HBRUSH)(COLOR_BTNFACE + 1);
    wc.hIcon = LoadIconW(nullptr, (LPCWSTR)IDI_APPLICATION);
    wc.lpszClassName = L"VoiceLabeller";
    RegisterClassExW(&wc);
    WNDCLASSEXW wv = {sizeof(wv)};
    wv.style = CS_DBLCLKS | CS_HREDRAW | CS_VREDRAW;
    wv.lpfnWndProc = wave_proc;
    wv.hInstance = inst;
    wv.hCursor = LoadCursorW(nullptr, (LPCWSTR)IDC_IBEAM);
    wv.lpszClassName = L"VoiceWave";
    RegisterClassExW(&wv);
    app.can_split = labels::has_splits(app.db);
    wchar_t title[MAX_PATH + 32];
    swprintf(title, MAX_PATH + 32, L"Voice labels \x2014 %ls", app.db_path);
    UINT dpi = GetDpiForSystem();
    HWND w = CreateWindowExW(0, wc.lpszClassName, title, WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN, CW_USEDEFAULT, CW_USEDEFAULT,
                             MulDiv(1280, dpi, 96), MulDiv(760, dpi, 96), nullptr, nullptr, inst, nullptr);
    if (!w) return 1;
    load(false);
    SetTimer(w, kTimerNewer, 10000, nullptr);
    ShowWindow(w, show);
    UpdateWindow(w);

    ACCEL keys[] = {
        {FCONTROL | FVIRTKEY, VK_RETURN, IDC_IDENTIFY},
        {FCONTROL | FVIRTKEY, 'N', IDC_NOTSPEECH},
        {FCONTROL | FVIRTKEY, 'U', IDC_UNCLEAR},
        {FCONTROL | FVIRTKEY, 'W', IDC_WORDS},
        {FCONTROL | FVIRTKEY, 'S', IDC_SAVE},
        {FCONTROL | FVIRTKEY, VK_SPACE, IDC_PLAY},
        {FVIRTKEY, VK_ESCAPE, IDC_STOP},
        {FVIRTKEY, VK_F5, IDC_REFRESH},
    };
    HACCEL accel = CreateAcceleratorTableW(keys, (int)(sizeof(keys) / sizeof(keys[0])));
    MSG m;
    while (GetMessageW(&m, nullptr, 0, 0) > 0) {
        if (TranslateAcceleratorW(w, accel, &m)) continue;
        if (IsDialogMessageW(w, &m)) continue;
        TranslateMessage(&m);
        DispatchMessageW(&m);
    }
    DestroyAcceleratorTable(accel);
    labels::clips_free(&app.clips);
    labels::close(app.db);
    LocalFree(argv);
    return 0;
}
