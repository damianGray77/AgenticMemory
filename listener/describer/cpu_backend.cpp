// The CPU backend: the plain reference every other backend is compared with. Sums that decide accuracy (statistics,
// the loss) accumulate in double.
#include "backend.h"

#include <cmath>
#include <cstdlib>
#include <cstring>
#include <vector>

namespace {

struct Cpu : Backend {
    const char* name() const override { return "cpu"; }
    float* alloc(size_t n) override { return (float*)calloc(n ? n : 1, sizeof(float)); }
    void free(float* p) override { ::free(p); }
    void upload(float* d, const float* s, size_t n) override { memcpy(d, s, n * sizeof(float)); }
    void download(float* d, const float* s, size_t n) override { memcpy(d, s, n * sizeof(float)); }
    void zero(float* p, size_t n) override { memset(p, 0, n * sizeof(float)); }

    void gemm(bool ta, bool tb, int M, int N, int K, float alpha, const float* A, const float* B, float beta, float* C) override {
#pragma omp parallel for schedule(static)
        for (int i = 0; i < M; i++) {
            float* c = C + (size_t)i * N;
            if (beta == 0) for (int j = 0; j < N; j++) c[j] = 0;
            else if (beta != 1) for (int j = 0; j < N; j++) c[j] *= beta;
            for (int k = 0; k < K; k++) {
                float a = alpha * (ta ? A[(size_t)k * M + i] : A[(size_t)i * K + k]);
                if (a == 0) continue;
                if (!tb) { const float* b = B + (size_t)k * N; for (int j = 0; j < N; j++) c[j] += a * b[j]; }
                else for (int j = 0; j < N; j++) c[j] += a * B[(size_t)j * K + k];
            }
        }
    }

    void splice(const float* in, float* out, int B, int tin, int cin, const int* off, int k) override {
        int tout = tin - (off[k - 1] - off[0]);
#pragma omp parallel for
        for (int b = 0; b < B; b++)
            for (int t = 0; t < tout; t++)
                for (int j = 0; j < k; j++)
                    memcpy(out + (((size_t)b * tout + t) * k + j) * cin, in + ((size_t)b * tin + t + off[j] - off[0]) * cin, cin * sizeof(float));
    }
    void splice_back(const float* dout, float* din, int B, int tin, int cin, const int* off, int k) override {
        int tout = tin - (off[k - 1] - off[0]);
#pragma omp parallel for
        for (int b = 0; b < B; b++)
            for (int t = 0; t < tout; t++)
                for (int j = 0; j < k; j++) {
                    const float* s = dout + (((size_t)b * tout + t) * k + j) * cin;
                    float* d = din + ((size_t)b * tin + t + off[j] - off[0]) * cin;
                    for (int c = 0; c < cin; c++) d[c] += s[c];
                }
    }

    void add_bias(float* y, const float* b, int rows, int cols) override {
#pragma omp parallel for
        for (int r = 0; r < rows; r++) for (int c = 0; c < cols; c++) y[(size_t)r * cols + c] += b[c];
    }
    void bias_grad(const float* dy, float* db, int rows, int cols) override {
#pragma omp parallel for
        for (int c = 0; c < cols; c++) { double s = 0; for (int r = 0; r < rows; r++) s += dy[(size_t)r * cols + c]; db[c] += (float)s; }
    }
    void relu(float* y, size_t n) override {
#pragma omp parallel for
        for (long long i = 0; i < (long long)n; i++) if (y[i] < 0) y[i] = 0;
    }
    void relu_back(const float* y, float* dy, size_t n) override {
#pragma omp parallel for
        for (long long i = 0; i < (long long)n; i++) if (y[i] <= 0) dy[i] = 0;
    }

    void bn_train(const float* x, float* y, float* xhat, float* istd, const float* gamma, const float* beta, float* rmean,
                  float* rvar, int rows, int cols, float momentum) override {
#pragma omp parallel for
        for (int c = 0; c < cols; c++) {
            double s = 0, ss = 0;
            for (int r = 0; r < rows; r++) { double v = x[(size_t)r * cols + c]; s += v; ss += v * v; }
            double mean = s / rows, var = ss / rows - mean * mean;
            if (var < 0) var = 0;
            double is = 1.0 / std::sqrt(var + 1e-5);
            istd[c] = (float)is;
            for (int r = 0; r < rows; r++) {
                size_t i = (size_t)r * cols + c;
                float h = (float)((x[i] - mean) * is);
                xhat[i] = h;
                y[i] = gamma[c] * h + beta[c];
            }
            rmean[c] = (float)(momentum * rmean[c] + (1 - momentum) * mean);
            rvar[c] = (float)(momentum * rvar[c] + (1 - momentum) * var);
        }
    }
    void bn_infer(const float* x, float* y, const float* gamma, const float* beta, const float* rmean, const float* rvar,
                  int rows, int cols) override {
#pragma omp parallel for
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++) {
                size_t i = (size_t)r * cols + c;
                y[i] = gamma[c] * (x[i] - rmean[c]) / std::sqrt(rvar[c] + 1e-5f) + beta[c];
            }
    }
    void bn_back(const float* dy, const float* xhat, const float* istd, const float* gamma, float* dx, float* dgamma,
                 float* dbeta, int rows, int cols) override {
#pragma omp parallel for
        for (int c = 0; c < cols; c++) {
            double sdy = 0, sdyx = 0;
            for (int r = 0; r < rows; r++) { size_t i = (size_t)r * cols + c; sdy += dy[i]; sdyx += (double)dy[i] * xhat[i]; }
            dgamma[c] += (float)sdyx;
            dbeta[c] += (float)sdy;
            double k = gamma[c] * istd[c] / rows;
            for (int r = 0; r < rows; r++) {
                size_t i = (size_t)r * cols + c;
                dx[i] = (float)(k * (rows * (double)dy[i] - sdy - xhat[i] * sdyx));
            }
        }
    }

    void stats_pool(const float* in, float* out, int B, int T, int c) override {
#pragma omp parallel for
        for (int b = 0; b < B; b++)
            for (int ch = 0; ch < c; ch++) {
                double s = 0, ss = 0;
                for (int t = 0; t < T; t++) { double v = in[((size_t)b * T + t) * c + ch]; s += v; ss += v * v; }
                double mean = s / T, var = ss / T - mean * mean;
                if (var < 0) var = 0;
                out[(size_t)b * 2 * c + ch] = (float)mean;
                out[(size_t)b * 2 * c + c + ch] = (float)std::sqrt(var + 1e-5);
            }
    }
    void stats_pool_back(const float* in, const float* out, const float* dout, float* din, int B, int T, int c) override {
#pragma omp parallel for
        for (int b = 0; b < B; b++)
            for (int ch = 0; ch < c; ch++) {
                float mean = out[(size_t)b * 2 * c + ch], sd = out[(size_t)b * 2 * c + c + ch];
                float dm = dout[(size_t)b * 2 * c + ch] / T, ds = dout[(size_t)b * 2 * c + c + ch] / (T * sd);
                for (int t = 0; t < T; t++) {
                    size_t i = ((size_t)b * T + t) * c + ch;
                    din[i] = dm + ds * (in[i] - mean);
                }
            }
    }

    double am_softmax(const float* e, const float* W, const int* labels, int B, int E, int K, float s, float m, float* de,
                      float* dW, int* right) override {
        std::vector<double> wn(K);
        for (int k = 0; k < K; k++) { double q = 0; for (int j = 0; j < E; j++) q += (double)W[(size_t)k * E + j] * W[(size_t)k * E + j]; wn[k] = std::sqrt(q) + 1e-12; }
        std::vector<double> dWn((size_t)K * E, 0.0);   // gradient w.r.t. the normalised weights
        double loss = 0;
        int ok = 0;
        std::vector<double> u(E), cosv(K), p(K), du(E);
        for (int b = 0; b < B; b++) {
            const float* x = e + (size_t)b * E;
            double n = 0;
            for (int j = 0; j < E; j++) n += (double)x[j] * x[j];
            n = std::sqrt(n) + 1e-12;
            for (int j = 0; j < E; j++) u[j] = x[j] / n;
            int y = labels[b], best = 0;
            double mx = -1e300;
            for (int k = 0; k < K; k++) {
                double c = 0;
                for (int j = 0; j < E; j++) c += u[j] * W[(size_t)k * E + j] / wn[k];
                cosv[k] = c;
                if (c > cosv[best]) best = k;
                p[k] = s * (c - (k == y ? m : 0));
                if (p[k] > mx) mx = p[k];
            }
            ok += best == y;
            double sum = 0;
            for (int k = 0; k < K; k++) { p[k] = std::exp(p[k] - mx); sum += p[k]; }
            loss += -std::log(p[y] / sum);
            for (int j = 0; j < E; j++) du[j] = 0;
            for (int k = 0; k < K; k++) {
                double g = s * (p[k] / sum - (k == y ? 1 : 0)) / B;     // d loss / d cos_k
                if (g == 0) continue;
                for (int j = 0; j < E; j++) { du[j] += g * W[(size_t)k * E + j] / wn[k]; dWn[(size_t)k * E + j] += g * u[j]; }
            }
            double dot = 0;
            for (int j = 0; j < E; j++) dot += du[j] * u[j];
            for (int j = 0; j < E; j++) de[(size_t)b * E + j] = (float)((du[j] - u[j] * dot) / n);
        }
        for (int k = 0; k < K; k++) {
            double dot = 0;
            for (int j = 0; j < E; j++) dot += dWn[(size_t)k * E + j] * W[(size_t)k * E + j] / wn[k];
            for (int j = 0; j < E; j++) dW[(size_t)k * E + j] += (float)((dWn[(size_t)k * E + j] - W[(size_t)k * E + j] / wn[k] * dot) / wn[k]);
        }
        if (right) *right = ok;
        return loss / B;
    }

    void adam(float* p, const float* g, float* m, float* v, size_t n, float lr, float b1, float b2, float eps, float wd, int step) override {
        double c1 = 1 - std::pow(b1, step), c2 = 1 - std::pow(b2, step);
#pragma omp parallel for
        for (long long i = 0; i < (long long)n; i++) {
            m[i] = b1 * m[i] + (1 - b1) * g[i];
            v[i] = b2 * v[i] + (1 - b2) * g[i] * g[i];
            p[i] -= lr * (float)((m[i] / c1) / (std::sqrt(v[i] / c2) + eps) + wd * p[i]);
        }
    }

    void mean_norm(float* x, int B, int T, int c) override {
#pragma omp parallel for
        for (int b = 0; b < B; b++)
            for (int ch = 0; ch < c; ch++) {
                double s = 0;
                for (int t = 0; t < T; t++) s += x[((size_t)b * T + t) * c + ch];
                float mean = (float)(s / T);
                for (int t = 0; t < T; t++) x[((size_t)b * T + t) * c + ch] -= mean;
            }
    }
};

}  // namespace

Backend* cpu_backend() {
    static Cpu cpu;
    return &cpu;
}
