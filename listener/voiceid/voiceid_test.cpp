// voiceid_test: checks the voiceid arithmetic, and drives labels_store (the labelling window's database
// half) from the command line, so the window's every database action can be tested on a copy.
//
//   voiceid_test math                                  unit tests of voiceid.cpp (exit 1 on a failure)
//   voiceid_test show    <db> [open|score|identified|all]
//   voiceid_test label   <db> <clip id> <owner> [corrected text]     mark one clip identified
//   voiceid_test range   <db> <from heard_at> <to heard_at> <owner>  mark every open clip in a time range
//   voiceid_test own     <db> <from heard_at> <to heard_at>          mark a range, each with its enrolled guess
//   voiceid_test save    <db> <clip id> <owner>                      set the owner, leave it open
//   voiceid_test words   <db> <clip id> <owner> [text]               identify the voice, mark the words unclear
//   voiceid_test unlabel <db> <clip id>                              un-identify (rebuilds the profiles)
//   voiceid_test rebuild <db>
//   voiceid_test profiles <db>                                       learned profiles and trust ratings
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>

#include <math.h>
#include <stdio.h>
#include <string.h>
#include <wchar.h>

#include "labels_store.h"
#include "voiceid.h"

namespace {

int failures = 0;

void check(bool ok, const char* what) {
    printf("  %s  %s\n", ok ? "ok  " : "FAIL", what);
    if (!ok) ++failures;
}

bool near_(double a, double b, double tol) { return fabs(a - b) <= tol; }

// xorshift64*, and a Gaussian from it (Box-Muller): deterministic test voices.
uint64_t rng = 0x9E3779B97F4A7C15ull;
double uniform() {
    rng ^= rng >> 12;
    rng ^= rng << 25;
    rng ^= rng >> 27;
    return (double)((rng * 2685821657736338717ull) >> 11) / 9007199254740992.0;
}
double gauss() {
    double u = uniform(), v = uniform();
    if (u < 1e-12) u = 1e-12;
    return sqrt(-2 * log(u)) * cos(6.283185307179586 * v);
}

constexpr int kDim = 64;

void random_unit(float* v) {
    for (int i = 0; i < kDim; ++i) v[i] = (float)gauss();
    vid_normalize(v, kDim);
}

// A clip of a voice: its direction plus noise, unit length. noise 0.5 lands near cosine 0.9.
void sample(const float* voice, float noise, float* out) {
    for (int i = 0; i < kDim; ++i) out[i] = voice[i] + noise * (float)gauss() / sqrtf((float)kDim);
    vid_normalize(out, kDim);
}

int math() {
    printf("voiceid %d: math\n", vid_version());
    vid_rules rules;
    vid_default_rules(&rules);

    float a[kDim], b[kDim];
    random_unit(a);
    for (int i = 0; i < kDim; ++i) b[i] = a[i] * 3.0f;
    check(near_(vid_cosine(a, b, kDim), 1.0, 1e-5), "cosine ignores length");
    for (int i = 0; i < kDim; ++i) b[i] = -a[i];
    check(near_(vid_cosine(a, b, kDim), -1.0, 1e-5), "cosine of opposite vectors is -1");
    float z[kDim] = {};
    check(vid_cosine(a, z, kDim) == 0.0f, "cosine with a zero vector is 0");
    for (int i = 0; i < kDim; ++i) b[i] = a[i] * 2.5f;
    check(near_(vid_normalize(b, kDim), 2.5, 1e-4) && near_(vid_cosine(a, b, kDim), 1.0, 1e-5), "normalize returns the old length");

    // A voice's mean is the plain mean of its unit prints; hit statistics are the cosines to the mean as it stood.
    constexpr int kVoices = 2;
    float means[kVoices * kDim] = {};
    vid_stats stats[kVoices] = {};
    float voice_a[kDim], voice_b[kDim];
    random_unit(voice_a);
    random_unit(voice_b);
    float prints[20][kDim];
    double expect_mean[kDim] = {};
    double cos_sum = 0;
    float running[kDim] = {};
    for (int k = 0; k < 20; ++k) {
        sample(voice_a, 0.6f, prints[k]);
        if (k > 0) cos_sum += vid_cosine(prints[k], running, kDim);
        for (int i = 0; i < kDim; ++i) {
            expect_mean[i] += prints[k][i] / 20.0;
            running[i] += (prints[k][i] - running[i]) / (k + 1);
        }
        vid_learn(prints[k], kDim, means, stats, kVoices, 0);
    }
    bool same = true;
    for (int i = 0; i < kDim; ++i) same = same && near_(means[i], expect_mean[i], 1e-5);
    check(same && stats[0].count == 20, "the mean is the plain mean of 20 unit prints");
    check(stats[0].hit_count == 19 && near_(stats[0].hit_mean, cos_sum / 19, 1e-5), "hit mean = mean cosine to the mean as it stood");
    check(stats[0].miss_count == 0 && stats[1].count == 0, "an only voice records no misses");

    // Voice B arrives; A records each B clip as a miss.
    for (int k = 0; k < 20; ++k) {
        float p[kDim];
        sample(voice_b, 0.6f, p);
        vid_learn(p, kDim, means, stats, kVoices, 1);
    }
    check(stats[0].miss_count == 20 && stats[1].miss_count == 0 && stats[1].count == 20, "A records B's clips as misses");
    // Other: misses for both, no mean.
    for (int k = 0; k < 10; ++k) {
        float p[kDim];
        random_unit(p);
        vid_learn(p, kDim, means, stats, kVoices, -1);
    }
    check(stats[0].miss_count == 30 && stats[1].miss_count == 10 && stats[0].count == 20, "Other clips are misses for every voice, and join no mean");

    float bar_a = vid_bar(&stats[0], &rules);
    float sh = vid_spread(stats[0].hit_m2, stats[0].hit_count);
    check(bar_a < stats[0].hit_mean && bar_a >= stats[0].hit_mean - rules.spread_k * (sh > rules.spread_floor ? sh : rules.spread_floor) - 1e-6,
          "A's bar sits below its hits, no lower than mean - k spreads");
    check(bar_a > stats[0].miss_mean, "A's bar sits above its misses");

    vid_stats fresh = {};
    check(vid_bar(&fresh, &rules) == rules.fallback_bar, "a voice without statistics uses the fallback bar");

    // Decisions on new clips.
    int right = 0, total = 0, others = 0;
    for (int k = 0; k < 200; ++k) {
        float p[kDim];
        int truth = k % 2;
        sample(truth == 0 ? voice_a : voice_b, 0.6f, p);
        float score = 0, bar = 0;
        int got = vid_decide(p, kDim, means, stats, kVoices, &rules, &score, &bar);
        right += got == truth;
        ++total;
    }
    for (int k = 0; k < 200; ++k) {
        float p[kDim];
        random_unit(p);
        others += vid_decide(p, kDim, means, stats, kVoices, &rules, nullptr, nullptr) == -1;
    }
    printf("        (known voices %d/%d right, unknown voices %d/200 called Other)\n", right, total, others);
    check(right >= 190, "new clips of A and B are named right (>= 95%)");
    check(others >= 195, "never-heard voices are called Other (>= 97.5%)");
    check(vid_decide(a, kDim, means, stats, 0, &rules, nullptr, nullptr) == -2, "no profiles at all = no guess");

    // Trust: 7 of 10 right -> 70%, Wilson lower bound 0.3968.
    uint8_t outcomes[10] = {1, 1, 0, 1, 1, 0, 1, 1, 0, 1};
    vid_trust t;
    vid_trust_rate(outcomes, 10, 200, &t);
    check(t.scored == 10 && t.correct == 7 && near_(t.share, 0.7, 1e-6) && near_(t.low, 0.3968, 5e-4), "trust: 7 of 10 = 70%, lower bound 39.7%");
    vid_trust_rate(outcomes, 10, 4, &t);
    check(t.scored == 4 && t.correct == 3, "trust counts only the newest `window` score clips");
    vid_trust_rate(outcomes, 0, 200, &t);
    check(t.scored == 0 && t.share == 0, "trust over no clips is 0 of 0");

    printf(failures ? "%d FAILED\n" : "all passed\n", failures);
    return failures ? 1 : 0;
}

void show_ratings(sqlite3* db) {
    labels::Rating r[labels::kMaxModels * 2];
    int n = labels::ratings(db, 200, r, labels::kMaxModels * 2);
    for (int i = 0; i < n; ++i)
        wprintf(L"  rating %-20ls %5.1f%% of %d labelled guesses (lower bound %4.1f%%)\n", r[i].model,
                100.0 * r[i].trust.share, r[i].trust.scored, 100.0 * r[i].trust.low);
    if (n == 0) wprintf(L"  (no guesses yet)\n");
}

void show_profiles(sqlite3* db) {
    static labels::Profiles p;
    labels::load_profiles(db, labels::kLearnedModel, &p);
    vid_rules rules;
    vid_default_rules(&rules);
    for (int v = 0; v < p.voices; ++v) {
        const vid_stats& s = p.stats[v];
        wprintf(L"  profile %-12ls %4d clips  hits %3d mean %.3f spread %.3f  misses %3d mean %.3f spread %.3f  bar %.3f\n",
                p.owner[v], s.count, s.hit_count, s.hit_mean, vid_spread(s.hit_m2, s.hit_count), s.miss_count, s.miss_mean,
                vid_spread(s.miss_m2, s.miss_count), vid_bar(&s, &rules));
    }
    if (p.voices == 0) wprintf(L"  (no learned profiles yet)\n");
    show_ratings(db);
}

int show(sqlite3* db, labels::Filter f) {
    static labels::Clips c;
    labels::clips_init(&c);
    wchar_t err[512];
    if (!labels::load(db, f, true, &c, err, 512)) {
        wprintf(L"%ls\n", err);
        return 1;
    }
    wprintf(L"%d clips\n", c.count);
    for (int i = 0; i < c.count; ++i) {
        const labels::Row& r = c.rows[i];
        wprintf(L"  %5lld %ls %5.1fs %ls %ls%ls", (long long)r.id, labels::str(&c, r.heard), r.duration, r.score_clip ? L"S" : L"-",
                r.identified ? L"I" : L"-", r.words_unclear ? L"W" : L"-");
        for (int m = 0; m < c.models; ++m)
            if (r.guess[m] >= 0) wprintf(L" %ls=%ls %.2f", c.model[m], labels::str(&c, r.guess[m]), r.score[m]);
            else wprintf(L" %ls=.", c.model[m]);
        wprintf(L" owner=%ls | %.60ls\n", labels::str(&c, r.owner), labels::str(&c, r.corrected >= 0 ? r.corrected : r.heard_text));
    }
    labels::clips_free(&c);
    return 0;
}

int report(bool ok, const labels::Outcome& o, const wchar_t* err) {
    if (!ok) {
        wprintf(L"failed: %ls\n", err);
        return 1;
    }
    wprintf(L"changed %d, skipped %d, learned %d%ls\n", o.changed, o.skipped, o.learned, o.rebuilt ? L", profiles rebuilt" : L"");
    return 0;
}

// Every open clip with from <= heard_at <= to; owner null = each clip's enrolled guess.
int range(sqlite3* db, const wchar_t* from, const wchar_t* to, const wchar_t* owner) {
    static labels::Clips c;
    labels::clips_init(&c);
    wchar_t err[512];
    if (!labels::load(db, labels::kOpen, false, &c, err, 512)) {
        wprintf(L"%ls\n", err);
        return 1;
    }
    static labels::Change ch[labels::kMaxRows];
    static wchar_t own[labels::kMaxRows][labels::kNameChars];
    int n = 0;
    for (int i = 0; i < c.count; ++i) {
        const wchar_t* h = labels::str(&c, c.rows[i].heard);
        if (wcscmp(h, from) < 0 || wcscmp(h, to) > 0) continue;
        ch[n].id = c.rows[i].id;
        ch[n].text = nullptr;
        ch[n].words_unclear = false;
        if (owner) ch[n].owner = owner;
        else {
            // The enrolled guess is model column 0; capitalised the way the window offers it.
            const wchar_t* g = c.rows[i].guess[0] >= 0 ? labels::str(&c, c.rows[i].guess[0]) : L"";
            wcsncpy_s(own[n], g, _TRUNCATE);
            if (own[n][0] >= L'a' && own[n][0] <= L'z') own[n][0] = (wchar_t)(own[n][0] - 32);
            ch[n].owner = own[n];
        }
        ++n;
    }
    labels::Outcome o;
    bool ok = labels::apply(db, labels::kIdentify, ch, n, &o, err, 512);
    labels::clips_free(&c);
    wprintf(L"%d clips in range: ", n);
    return report(ok, o, err);
}

}  // namespace

int wmain(int argc, wchar_t** argv) {
    if (argc >= 2 && wcscmp(argv[1], L"math") == 0) return math();
    if (argc < 3) {
        wprintf(L"usage: voiceid_test math | show|label|words|range|own|save|unlabel|split|parts|rebuild|profiles <db> ...\n");
        return 2;
    }
    sqlite3* db = nullptr;
    wchar_t err[512];
    if (!labels::open(argv[2], &db, err, 512)) {
        wprintf(L"%ls\n", err);
        return 1;
    }
    const wchar_t* cmd = argv[1];
    int rc = 2;
    labels::Outcome o;
    if (wcscmp(cmd, L"show") == 0) {
        labels::Filter f = labels::kOpen;
        if (argc > 3) {
            if (wcscmp(argv[3], L"score") == 0) f = labels::kOpenScore;
            else if (wcscmp(argv[3], L"identified") == 0) f = labels::kIdentified;
            else if (wcscmp(argv[3], L"all") == 0) f = labels::kAll;
        }
        rc = show(db, f);
    } else if ((wcscmp(cmd, L"label") == 0 || wcscmp(cmd, L"save") == 0) && argc >= 5) {
        labels::Change ch = {_wtoi64(argv[3]), argv[4], argc > 5 ? argv[5] : nullptr};
        rc = report(labels::apply(db, cmd[0] == L'l' ? labels::kIdentify : labels::kSave, &ch, 1, &o, err, 512), o, err);
    } else if (wcscmp(cmd, L"words") == 0 && argc >= 5) {
        labels::Change ch = {_wtoi64(argv[3]), argv[4], argc > 5 ? argv[5] : nullptr, true};
        rc = report(labels::apply(db, labels::kIdentify, &ch, 1, &o, err, 512), o, err);
    } else if (wcscmp(cmd, L"range") == 0 && argc >= 6) {
        rc = range(db, argv[3], argv[4], argv[5]);
    } else if (wcscmp(cmd, L"own") == 0 && argc >= 5) {
        rc = range(db, argv[3], argv[4], nullptr);
    } else if (wcscmp(cmd, L"unlabel") == 0 && argc >= 4) {
        labels::Change ch = {_wtoi64(argv[3]), nullptr, nullptr};
        rc = report(labels::apply(db, labels::kUnidentify, &ch, 1, &o, err, 512), o, err);
    } else if (wcscmp(cmd, L"split") == 0 && argc >= 5) {
        // split <db> <clip id> <cut seconds> [...]: prints the new part ids
        double cuts[labels::kMaxCuts];
        int nc = 0;
        for (int i = 4; i < argc && nc < labels::kMaxCuts; ++i) cuts[nc++] = _wtof(argv[i]);
        int64_t parts[labels::kMaxCuts + 1];
        int32_t np = 0;
        rc = labels::split(db, _wtoi64(argv[3]), cuts, nc, parts, &np, &o, err, 512) ? 0 : 1;
        if (rc) wprintf(L"failed: %ls\n", err);
        else {
            wprintf(L"split into %d parts%ls:", np, o.rebuilt ? L" (learned voices rebuilt)" : L"");
            for (int i = 0; i < np; ++i) wprintf(L" %lld", (long long)parts[i]);
            wprintf(L"\n");
        }
    } else if (wcscmp(cmd, L"parts") == 0 && argc >= 4) {
        int64_t parts[64];
        int32_t np = labels::parts_of(db, _wtoi64(argv[3]), parts, 64);
        wprintf(L"%d parts:", np);
        for (int i = 0; i < np; ++i) wprintf(L" %lld", (long long)parts[i]);
        wprintf(L"\n");
        rc = 0;
    } else if (wcscmp(cmd, L"rebuild") == 0) {
        rc = labels::rebuild(db, err, 512) ? 0 : 1;
        wprintf(rc ? L"failed: %ls\n" : L"rebuilt\n", err);
    } else if (wcscmp(cmd, L"profiles") == 0) {
        rc = 0;
    }
    if (rc == 0 && wcscmp(cmd, L"show") != 0) show_profiles(db);
    labels::close(db);
    return rc;
}
