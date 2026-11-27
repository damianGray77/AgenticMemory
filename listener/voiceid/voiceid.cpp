// voiceid: see voiceid.h. Plain loops, no allocation, no standard library beyond <math.h>.
#include "voiceid.h"

#include <math.h>

extern "C" {

int32_t vid_version(void) { return VID_VERSION; }

void vid_default_rules(vid_rules* rules) {
    rules->fallback_bar = 0.72f;
    rules->spread_k = 2.0f;
    rules->spread_floor = 0.02f;
    rules->bar_min = 0.30f;
    rules->bar_max = 0.95f;
    rules->min_stats = 3;
}

float vid_cosine(const float* a, const float* b, int32_t dim) {
    double dot = 0, aa = 0, bb = 0;
    for (int32_t i = 0; i < dim; ++i) {
        dot += (double)a[i] * b[i];
        aa += (double)a[i] * a[i];
        bb += (double)b[i] * b[i];
    }
    if (aa <= 0 || bb <= 0) return 0.0f;
    return (float)(dot / sqrt(aa * bb));
}

float vid_normalize(float* v, int32_t dim) {
    double sum = 0;
    for (int32_t i = 0; i < dim; ++i) sum += (double)v[i] * v[i];
    double len = sqrt(sum);
    if (len <= 0) return 0.0f;
    float inv = (float)(1.0 / len);
    for (int32_t i = 0; i < dim; ++i) v[i] *= inv;
    return (float)len;
}

float vid_spread(double m2, int32_t n) {
    if (n < 2 || m2 <= 0) return 0.0f;
    return (float)sqrt(m2 / (n - 1));
}

float vid_bar(const vid_stats* s, const vid_rules* r) {
    float bar = r->fallback_bar;
    if (s->hit_count >= r->min_stats) {
        float sh = vid_spread(s->hit_m2, s->hit_count);
        if (sh < r->spread_floor) sh = r->spread_floor;
        bar = (float)s->hit_mean - r->spread_k * sh;
        if (s->miss_count >= r->min_stats && s->miss_mean < s->hit_mean) {
            float sm = vid_spread(s->miss_m2, s->miss_count);
            if (sm < r->spread_floor) sm = r->spread_floor;
            // Equal-error point between the hit and miss bell curves: as many spreads above the miss
            // mean as below the hit mean.
            float even = (float)((s->hit_mean * sm + s->miss_mean * sh) / (sh + sm));
            if (even > bar) bar = even;
        }
    }
    if (bar < r->bar_min) bar = r->bar_min;
    if (bar > r->bar_max) bar = r->bar_max;
    return bar;
}

int32_t vid_decide(const float* print, int32_t dim, const float* means, const vid_stats* stats,
                   int32_t voices, const vid_rules* rules, float* out_score, float* out_bar) {
    int32_t best = -2;
    float best_margin = 0, best_score = -1, best_bar = 0;
    for (int32_t v = 0; v < voices; ++v) {
        if (stats[v].count < 1) continue;
        float score = vid_cosine(print, means + (int64_t)v * dim, dim);
        float bar = vid_bar(&stats[v], rules);
        float margin = score - bar;
        if (best == -2 || margin > best_margin) {
            best = v;
            best_margin = margin;
            best_score = score;
            best_bar = bar;
        }
    }
    if (out_score) *out_score = best_score;
    if (out_bar) *out_bar = best_bar;
    if (best >= 0 && best_margin < 0) return -1;
    return best;
}

static void welford(int32_t* n, double* mean, double* m2, double x) {
    *n += 1;
    double d = x - *mean;
    *mean += d / *n;
    *m2 += d * (x - *mean);
}

void vid_learn(const float* print, int32_t dim, float* means, vid_stats* stats, int32_t voices,
               int32_t owner) {
    double sum = 0;
    for (int32_t i = 0; i < dim; ++i) sum += (double)print[i] * print[i];
    if (sum <= 0) return;
    // Statistics first, against every mean as it stood before this clip: the honest "how close
    // does a new clip land", which is the question the decision rule asks.
    for (int32_t v = 0; v < voices; ++v) {
        if (stats[v].count < 1) continue;
        double c = vid_cosine(print, means + (int64_t)v * dim, dim);
        if (v == owner) welford(&stats[v].hit_count, &stats[v].hit_mean, &stats[v].hit_m2, c);
        else welford(&stats[v].miss_count, &stats[v].miss_mean, &stats[v].miss_m2, c);
    }
    if (owner < 0 || owner >= voices) return;
    // Then the owner's mean takes the unit-length print in: mean += (x - mean) / n.
    float inv = (float)(1.0 / sqrt(sum));
    float* mean = means + (int64_t)owner * dim;
    int32_t n = ++stats[owner].count;
    float step = 1.0f / n;
    for (int32_t i = 0; i < dim; ++i) mean[i] += (print[i] * inv - mean[i]) * step;
}

void vid_trust_rate(const uint8_t* outcomes, int32_t n, int32_t window, vid_trust* out) {
    int32_t take = n < window ? n : window;
    if (take < 0) take = 0;
    int32_t correct = 0;
    for (int32_t i = 0; i < take; ++i) correct += outcomes[i] ? 1 : 0;
    out->scored = take;
    out->correct = correct;
    if (take == 0) {
        out->share = 0;
        out->low = 0;
        return;
    }
    double p = (double)correct / take, z = 1.96, z2 = z * z;
    double centre = p + z2 / (2.0 * take);
    double half = z * sqrt(p * (1 - p) / take + z2 / (4.0 * take * take));
    out->share = (float)p;
    out->low = (float)((centre - half) / (1 + z2 / take));
    if (out->low < 0) out->low = 0;
}

}  // extern "C"
