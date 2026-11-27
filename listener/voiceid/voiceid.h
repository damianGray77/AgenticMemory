// voiceid: the arithmetic of the voice identification candidates, behind a plain C interface.
//
// The listener (C#, through P/Invoke on voiceid.dll) and the labelling window (C++, linked to the
// same object) both use it, so the two can never disagree about what a voice's profile is or how a
// trust rating is counted. It holds no database code and allocates nothing: callers own every
// buffer. The home-built voice describer will live here later; for now it is:
//
//   - the running average per voice ("profile"): the mean of the unit-length voiceprints labelled
//     as that voice, with two running statistics, "hits" and "misses" (see vid_stats);
//   - the decision rule: which voice a voiceprint belongs to, or none of them (Other);
//   - the trust rating: a rolling share correct over the most recent score clips.
//
// A voiceprint is the fixed-length vector a voice describer (today WeSpeaker ResNet34, 256 values)
// turns a clip into. Two voiceprints are compared by cosine similarity: 1 = same direction.
// Every default below is provisional: a starting value to be replaced by measurement.
#pragma once

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define VID_VERSION 1

// One voice's running statistics. Kept beside its mean vector (dim floats), which the caller stores.
// Layout is fixed (48 bytes) because C# mirrors it.
typedef struct vid_stats {
    int32_t count;       // labelled clips averaged into the mean
    int32_t hit_count;   // clips of THIS voice compared with the mean as it stood before them
    double  hit_mean;    //   their mean cosine to it: how close a new clip of this voice lands
    double  hit_m2;      //   Welford's running sum of squared deviations of those cosines
    int32_t miss_count;  // labelled clips of ANYONE ELSE compared with this voice's mean
    int32_t reserved;    //   (padding; always 0)
    double  miss_mean;   //   their mean cosine: how close other voices come
    double  miss_m2;
} vid_stats;

// The decision rule's knobs. vid_default_rules fills the provisional values.
typedef struct vid_rules {
    float   fallback_bar;   // 0.72: the bar while a voice has too few statistics (today's enrolled bar)
    float   spread_k;       // 2.0: with hits only, the bar sits this many spreads below the hit mean
    float   spread_floor;   // 0.02: no spread is taken as smaller than this (a handful of clips can agree too well)
    float   bar_min;        // 0.30: the bar is never below this...
    float   bar_max;        // 0.95: ...or above this
    int32_t min_stats;      // 3: hits (and misses) needed before they set the bar
} vid_rules;

// A trust rating over the most recent score clips.
typedef struct vid_trust {
    int32_t scored;    // score clips it rests on (at most the window)
    int32_t correct;   // of those, how many the candidate got right
    float   share;     // correct / scored (0 when scored is 0)
    float   low;       // the share's 95% lower bound (Wilson): how far the rating could be luck
} vid_trust;

int32_t vid_version(void);
void    vid_default_rules(vid_rules* rules);

// Cosine similarity of two vectors of any length (0 if either is all zeros).
float   vid_cosine(const float* a, const float* b, int32_t dim);
// Scales v to unit length in place; returns its length before (0 leaves it alone).
float   vid_normalize(float* v, int32_t dim);
// The standard deviation behind a Welford m2 over n values (0 for fewer than 2).
float   vid_spread(double m2, int32_t n);

// The cosine a voiceprint must reach to count as this voice:
//   3+ hits and 3+ misses: the point where a hit and a miss are equally unlikely (the two taken as
//                          bell curves), but never below hit mean - k spreads, so a voice never
//                          heard before cannot slip in just because past impostors were far away;
//   hits only:             hit mean - k spreads;
//   otherwise:             fallback_bar.
// Clamped to [bar_min, bar_max].
float   vid_bar(const vid_stats* stats, const vid_rules* rules);

// Which of `voices` profiles (means: voices * dim floats, row-major; stats: voices entries) this
// voiceprint belongs to. Each voice with count >= 1 is scored by cosine to its mean minus its bar;
// the best margin wins if it is >= 0. Returns that voice's index, -1 for "none of them" (Other), or
// -2 when no voice has a profile yet (no guess at all). out_score / out_bar (either may be null):
// the cosine and the bar of the best-margin voice.
int32_t vid_decide(const float* print, int32_t dim, const float* means, const vid_stats* stats,
                   int32_t voices, const vid_rules* rules, float* out_score, float* out_bar);

// Learns one labelled voiceprint. owner = the index of its voice's profile, or -1 for a label that
// has no profile of its own (Other). Every other voice with a profile records the clip as a miss;
// the owner records it as a hit (when it already had a mean), then folds it into its mean.
// A new voice is a zeroed vid_stats and a zeroed mean row, passed in as the owner.
void    vid_learn(const float* print, int32_t dim, float* means, vid_stats* stats, int32_t voices,
                  int32_t owner);

// outcomes: newest first, 1 = the candidate's guess matched the label, 0 = it did not. Counts the
// first min(n, window) of them.
void    vid_trust_rate(const uint8_t* outcomes, int32_t n, int32_t window, vid_trust* out);

#ifdef __cplusplus
}
#endif
