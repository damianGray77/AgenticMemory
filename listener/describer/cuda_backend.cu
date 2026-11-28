// The graphics card backend: the same operations as cpu_backend.cpp, as CUDA kernels. "describer compare" checks
// one training step against the CPU reference. Column sums (biases, normalisation statistics) are split over row
// chunks and gathered with atomics, so they can differ from the CPU in the last bits, never more.
#include "backend.h"

#include <cuda_runtime.h>

#include <cmath>
#include <cstdio>
#include <vector>

namespace {

#define CK(x) do { cudaError_t e_ = (x); if (e_ != cudaSuccess) { fprintf(stderr, "CUDA %s at %s:%d\n", cudaGetErrorString(e_), __FILE__, __LINE__); exit(3); } } while (0)

inline unsigned blocks(size_t n, unsigned t = 256) { return (unsigned)((n + t - 1) / t); }

// ---- matrix multiply: 64x64 tiles, 16 deep, 256 threads computing 4x4 each ----
constexpr int TM = 64, TN = 64, TK = 16;

template <bool TA, bool TB>
__global__ void k_gemm(int M, int N, int K, float alpha, const float* __restrict__ A, const float* __restrict__ B, float beta, float* __restrict__ C) {
    __shared__ float As[TK][TM + 4];
    __shared__ float Bs[TK][TN + 4];
    int tx = threadIdx.x % 16, ty = threadIdx.x / 16;
    int row0 = blockIdx.y * TM, col0 = blockIdx.x * TN;
    float acc[4][4] = {};
    for (int k0 = 0; k0 < K; k0 += TK) {
        for (int i = threadIdx.x; i < TM * TK; i += 256) {
            int m, k;
            if (TA) { m = i % TM; k = i / TM; } else { k = i % TK; m = i / TK; }
            int gm = row0 + m, gk = k0 + k;
            As[k][m] = gm < M && gk < K ? (TA ? A[(size_t)gk * M + gm] : A[(size_t)gm * K + gk]) : 0.0f;
        }
        for (int i = threadIdx.x; i < TN * TK; i += 256) {
            int n, k;
            if (TB) { k = i % TK; n = i / TK; } else { n = i % TN; k = i / TN; }
            int gn = col0 + n, gk = k0 + k;
            Bs[k][n] = gn < N && gk < K ? (TB ? B[(size_t)gn * K + gk] : B[(size_t)gk * N + gn]) : 0.0f;
        }
        __syncthreads();
#pragma unroll
        for (int k = 0; k < TK; k++) {
            float a[4], b[4];
#pragma unroll
            for (int r = 0; r < 4; r++) a[r] = As[k][ty + 16 * r];
#pragma unroll
            for (int c = 0; c < 4; c++) b[c] = Bs[k][tx + 16 * c];
#pragma unroll
            for (int r = 0; r < 4; r++)
#pragma unroll
                for (int c = 0; c < 4; c++) acc[r][c] += a[r] * b[c];
        }
        __syncthreads();
    }
#pragma unroll
    for (int r = 0; r < 4; r++) {
        int gm = row0 + ty + 16 * r;
        if (gm >= M) continue;
#pragma unroll
        for (int c = 0; c < 4; c++) {
            int gn = col0 + tx + 16 * c;
            if (gn >= N) continue;
            float* p = C + (size_t)gm * N + gn;
            *p = alpha * acc[r][c] + (beta == 0.0f ? 0.0f : beta * *p);
        }
    }
}

struct Offsets { int v[8]; int k; };

__global__ void k_splice(const float* in, float* out, int B, int tin, int cin, Offsets o) {
    int tout = tin - (o.v[o.k - 1] - o.v[0]);
    size_t total = (size_t)B * tout * o.k * cin;
    for (size_t i = blockIdx.x * (size_t)blockDim.x + threadIdx.x; i < total; i += (size_t)gridDim.x * blockDim.x) {
        int c = (int)(i % cin);
        size_t r = i / cin;
        int j = (int)(r % o.k);
        size_t bt = r / o.k;
        int t = (int)(bt % tout), b = (int)(bt / tout);
        out[i] = in[((size_t)b * tin + t + o.v[j] - o.v[0]) * cin + c];
    }
}

// Gathers instead of scattering: din[b][t][c] += sum over j of dout[b][t - (off[j] - off[0])][j][c] where in range.
__global__ void k_splice_back(const float* dout, float* din, int B, int tin, int cin, Offsets o) {
    int tout = tin - (o.v[o.k - 1] - o.v[0]);
    size_t total = (size_t)B * tin * cin;
    for (size_t i = blockIdx.x * (size_t)blockDim.x + threadIdx.x; i < total; i += (size_t)gridDim.x * blockDim.x) {
        int c = (int)(i % cin);
        size_t bt = i / cin;
        int t = (int)(bt % tin), b = (int)(bt / tin);
        float s = 0;
        for (int j = 0; j < o.k; j++) {
            int to = t - (o.v[j] - o.v[0]);
            if (to >= 0 && to < tout) s += dout[(((size_t)b * tout + to) * o.k + j) * cin + c];
        }
        din[i] += s;
    }
}

__global__ void k_add_bias(float* y, const float* b, size_t rows, int cols) {
    size_t n = rows * cols;
    for (size_t i = blockIdx.x * (size_t)blockDim.x + threadIdx.x; i < n; i += (size_t)gridDim.x * blockDim.x) y[i] += b[i % cols];
}

// Column sums of a (and of a*b when b is given) over a chunk of rows per block row, added into double sums.
__global__ void k_colsum(const float* a, const float* b, double* s1, double* s2, int rows, int cols, int chunk) {
    int c = blockIdx.x * blockDim.x + threadIdx.x;
    if (c >= cols) return;
    int r0 = blockIdx.y * chunk, r1 = min(rows, r0 + chunk);
    double x = 0, y = 0;
    for (int r = r0; r < r1; r++) {
        float v = a[(size_t)r * cols + c];
        x += v;
        y += b ? (double)v * b[(size_t)r * cols + c] : (double)v * v;
    }
    atomicAdd(&s1[c], x);
    if (s2) atomicAdd(&s2[c], y);
}

__global__ void k_add_double(float* dst, const double* s, int n) {
    int i = blockIdx.x * blockDim.x + threadIdx.x;
    if (i < n) dst[i] += (float)s[i];
}

__global__ void k_relu(float* y, size_t n) {
    for (size_t i = blockIdx.x * (size_t)blockDim.x + threadIdx.x; i < n; i += (size_t)gridDim.x * blockDim.x) if (y[i] < 0) y[i] = 0;
}
__global__ void k_relu_back(const float* y, float* dy, size_t n) {
    for (size_t i = blockIdx.x * (size_t)blockDim.x + threadIdx.x; i < n; i += (size_t)gridDim.x * blockDim.x) if (y[i] <= 0) dy[i] = 0;
}

__global__ void k_bn_stats(const double* s, const double* ss, float* mean, float* istd, float* rmean, float* rvar, int rows, int cols, float mom) {
    int c = blockIdx.x * blockDim.x + threadIdx.x;
    if (c >= cols) return;
    double m = s[c] / rows, v = ss[c] / rows - m * m;
    if (v < 0) v = 0;
    mean[c] = (float)m;
    istd[c] = (float)(1.0 / sqrt(v + 1e-5));
    rmean[c] = (float)(mom * rmean[c] + (1 - mom) * m);
    rvar[c] = (float)(mom * rvar[c] + (1 - mom) * v);
}
__global__ void k_bn_apply(const float* x, float* y, float* xhat, const float* mean, const float* istd, const float* g, const float* be, size_t rows, int cols) {
    size_t n = rows * cols;
    for (size_t i = blockIdx.x * (size_t)blockDim.x + threadIdx.x; i < n; i += (size_t)gridDim.x * blockDim.x) {
        int c = (int)(i % cols);
        float h = (x[i] - mean[c]) * istd[c];
        if (xhat) xhat[i] = h;
        y[i] = g[c] * h + be[c];
    }
}
__global__ void k_bn_infer_stats(const float* rmean, const float* rvar, float* mean, float* istd, int cols) {
    int c = blockIdx.x * blockDim.x + threadIdx.x;
    if (c < cols) { mean[c] = rmean[c]; istd[c] = 1.0f / sqrtf(rvar[c] + 1e-5f); }
}
__global__ void k_bn_back(const float* dy, const float* xhat, const float* istd, const float* g, const double* sdy, const double* sdyx,
                          float* dx, size_t rows, int cols) {
    size_t n = rows * cols;
    for (size_t i = blockIdx.x * (size_t)blockDim.x + threadIdx.x; i < n; i += (size_t)gridDim.x * blockDim.x) {
        int c = (int)(i % cols);
        float k = g[c] * istd[c] / rows;
        float h = xhat[i];
        dx[i] = k * (rows * dy[i] - (float)sdy[c] - h * (float)sdyx[c]);
    }
}

__global__ void k_pool(const float* in, float* out, int B, int T, int c) {
    int i = blockIdx.x * blockDim.x + threadIdx.x;
    if (i >= B * c) return;
    int b = i / c, ch = i % c;
    double s = 0, ss = 0;
    for (int t = 0; t < T; t++) { double v = in[((size_t)b * T + t) * c + ch]; s += v; ss += v * v; }
    double m = s / T, v = ss / T - m * m;
    if (v < 0) v = 0;
    out[(size_t)b * 2 * c + ch] = (float)m;
    out[(size_t)b * 2 * c + c + ch] = (float)sqrt(v + 1e-5);
}
__global__ void k_pool_back(const float* in, const float* out, const float* dout, float* din, int B, int T, int c) {
    size_t n = (size_t)B * T * c;
    for (size_t i = blockIdx.x * (size_t)blockDim.x + threadIdx.x; i < n; i += (size_t)gridDim.x * blockDim.x) {
        int ch = (int)(i % c);
        int b = (int)(i / ((size_t)T * c));
        float m = out[(size_t)b * 2 * c + ch], sd = out[(size_t)b * 2 * c + c + ch];
        din[i] = dout[(size_t)b * 2 * c + ch] / T + dout[(size_t)b * 2 * c + c + ch] / (T * sd) * (in[i] - m);
    }
}

__global__ void k_mean_norm(float* x, int B, int T, int c) {
    int i = blockIdx.x * blockDim.x + threadIdx.x;
    if (i >= B * c) return;
    int b = i / c, ch = i % c;
    double s = 0;
    for (int t = 0; t < T; t++) s += x[((size_t)b * T + t) * c + ch];
    float m = (float)(s / T);
    for (int t = 0; t < T; t++) x[((size_t)b * T + t) * c + ch] -= m;
}

// One block per row: u = x / |x|, keeping |x|.
__global__ void k_rownorm(const float* x, float* u, float* len, int E) {
    __shared__ double red[256];
    int r = blockIdx.x;
    double s = 0;
    for (int j = threadIdx.x; j < E; j += blockDim.x) { float v = x[(size_t)r * E + j]; s += (double)v * v; }
    red[threadIdx.x] = s;
    __syncthreads();
    for (int w = blockDim.x / 2; w > 0; w >>= 1) { if (threadIdx.x < w) red[threadIdx.x] += red[threadIdx.x + w]; __syncthreads(); }
    float n = (float)sqrt(red[0]) + 1e-12f;
    if (threadIdx.x == 0) len[r] = n;
    for (int j = threadIdx.x; j < E; j += blockDim.x) u[(size_t)r * E + j] = x[(size_t)r * E + j] / n;
}
// One block per row: dx = (du - u (u . du)) / |x|, written to dx (or added when add).
__global__ void k_rownorm_back(const float* u, const float* len, const float* du, float* dx, int E, int add) {
    __shared__ double red[256];
    int r = blockIdx.x;
    double s = 0;
    for (int j = threadIdx.x; j < E; j += blockDim.x) s += (double)u[(size_t)r * E + j] * du[(size_t)r * E + j];
    red[threadIdx.x] = s;
    __syncthreads();
    for (int w = blockDim.x / 2; w > 0; w >>= 1) { if (threadIdx.x < w) red[threadIdx.x] += red[threadIdx.x + w]; __syncthreads(); }
    float dot = (float)red[0], n = len[r];
    for (int j = threadIdx.x; j < E; j += blockDim.x) {
        size_t i = (size_t)r * E + j;
        float v = (du[i] - u[i] * dot) / n;
        dx[i] = add ? dx[i] + v : v;
    }
}
// One block per example: softmax over s (cos - m [k == y]); writes d loss / d cos (scaled by 1/B), the loss and
// whether the largest cosine is the right class.
__global__ void k_am_softmax(const float* cosv, const int* y, float* dcos, float* loss, int* right, int K, float s, float m, int B) {
    __shared__ float rmax[256];
    __shared__ int rarg[256];
    __shared__ double rsum[256];
    int b = blockIdx.x;
    const float* c = cosv + (size_t)b * K;
    int lab = y[b];
    float mx = -1e30f;
    int arg = 0;
    float cmax = -1e30f;
    for (int k = threadIdx.x; k < K; k += blockDim.x) {
        float z = s * (c[k] - (k == lab ? m : 0.0f));
        mx = fmaxf(mx, z);
        if (c[k] > cmax) { cmax = c[k]; arg = k; }
    }
    rmax[threadIdx.x] = mx;
    __syncthreads();
    for (int w = blockDim.x / 2; w > 0; w >>= 1) { if (threadIdx.x < w) rmax[threadIdx.x] = fmaxf(rmax[threadIdx.x], rmax[threadIdx.x + w]); __syncthreads(); }
    mx = rmax[0];
    __syncthreads();
    // argmax of cos
    rmax[threadIdx.x] = cmax;
    rarg[threadIdx.x] = arg;
    __syncthreads();
    for (int w = blockDim.x / 2; w > 0; w >>= 1) {
        if (threadIdx.x < w && (rmax[threadIdx.x + w] > rmax[threadIdx.x] || (rmax[threadIdx.x + w] == rmax[threadIdx.x] && rarg[threadIdx.x + w] < rarg[threadIdx.x]))) {
            rmax[threadIdx.x] = rmax[threadIdx.x + w];
            rarg[threadIdx.x] = rarg[threadIdx.x + w];
        }
        __syncthreads();
    }
    double sum = 0;
    for (int k = threadIdx.x; k < K; k += blockDim.x) sum += exp((double)(s * (c[k] - (k == lab ? m : 0.0f)) - mx));
    rsum[threadIdx.x] = sum;
    __syncthreads();
    for (int w = blockDim.x / 2; w > 0; w >>= 1) { if (threadIdx.x < w) rsum[threadIdx.x] += rsum[threadIdx.x + w]; __syncthreads(); }
    double total = rsum[0];
    for (int k = threadIdx.x; k < K; k += blockDim.x) {
        double p = exp((double)(s * (c[k] - (k == lab ? m : 0.0f)) - mx)) / total;
        dcos[(size_t)b * K + k] = (float)(s * (p - (k == lab ? 1.0 : 0.0)) / B);
    }
    if (threadIdx.x == 0) {
        loss[b] = (float)(-(s * (c[lab] - m) - mx) + log(total));
        right[b] = rarg[0] == lab;
    }
}

__global__ void k_adam(float* p, const float* g, float* m, float* v, size_t n, float lr, float b1, float b2, float eps, float wd, float c1, float c2) {
    for (size_t i = blockIdx.x * (size_t)blockDim.x + threadIdx.x; i < n; i += (size_t)gridDim.x * blockDim.x) {
        float gi = g[i];
        float mi = b1 * m[i] + (1 - b1) * gi, vi = b2 * v[i] + (1 - b2) * gi * gi;
        m[i] = mi;
        v[i] = vi;
        p[i] -= lr * ((mi / c1) / (sqrtf(vi / c2) + eps) + wd * p[i]);
    }
}

unsigned grid(size_t n) { size_t b = (n + 255) / 256; return (unsigned)(b > 65535 * 4 ? 65535 * 4 : b); }

struct Cuda : Backend {
    double* _d1 = nullptr;
    double* _d2 = nullptr;
    int _dn = 0;
    float* _f1 = nullptr;     // per-column scratch (mean)
    int _fn = 0;
    // am-softmax scratch
    float *_u = nullptr, *_ulen = nullptr, *_wn = nullptr, *_wlen = nullptr, *_cos = nullptr, *_dcos = nullptr, *_du = nullptr, *_dwn = nullptr, *_loss = nullptr;
    int *_y = nullptr, *_right = nullptr;
    size_t _amB = 0, _amK = 0, _amE = 0;

    const char* name() const override { return "cuda"; }
    float* alloc(size_t n) override {
        float* p = nullptr;
        CK(cudaMalloc(&p, (n ? n : 1) * sizeof(float)));
        CK(cudaMemset(p, 0, (n ? n : 1) * sizeof(float)));
        return p;
    }
    void free(float* p) override { if (p) cudaFree(p); }
    void upload(float* d, const float* s, size_t n) override { if (n) CK(cudaMemcpy(d, s, n * sizeof(float), cudaMemcpyHostToDevice)); }
    void download(float* d, const float* s, size_t n) override { if (n) CK(cudaMemcpy(d, s, n * sizeof(float), cudaMemcpyDeviceToHost)); }
    void zero(float* p, size_t n) override { if (n) CK(cudaMemsetAsync(p, 0, n * sizeof(float))); }
    void sync() override { CK(cudaGetLastError()); CK(cudaDeviceSynchronize()); }

    void cols(int n) {
        if (n <= _dn) return;
        if (_d1) { cudaFree(_d1); cudaFree(_d2); cudaFree(_f1); }
        CK(cudaMalloc(&_d1, n * sizeof(double)));
        CK(cudaMalloc(&_d2, n * sizeof(double)));
        CK(cudaMalloc(&_f1, n * sizeof(float)));
        _dn = _fn = n;
    }
    void colsums(const float* a, const float* b, int rows, int c, bool second) {
        cols(c);
        CK(cudaMemsetAsync(_d1, 0, c * sizeof(double)));
        CK(cudaMemsetAsync(_d2, 0, c * sizeof(double)));
        int chunk = 256;
        dim3 g(blocks(c, 128), (rows + chunk - 1) / chunk);
        k_colsum<<<g, 128>>>(a, b, _d1, second ? _d2 : nullptr, rows, c, chunk);
    }

    void gemm(bool ta, bool tb, int M, int N, int K, float alpha, const float* A, const float* B, float beta, float* C) override {
        dim3 g((N + TN - 1) / TN, (M + TM - 1) / TM);
        if (!ta && !tb) k_gemm<false, false><<<g, 256>>>(M, N, K, alpha, A, B, beta, C);
        else if (!ta && tb) k_gemm<false, true><<<g, 256>>>(M, N, K, alpha, A, B, beta, C);
        else if (ta && !tb) k_gemm<true, false><<<g, 256>>>(M, N, K, alpha, A, B, beta, C);
        else k_gemm<true, true><<<g, 256>>>(M, N, K, alpha, A, B, beta, C);
    }
    static Offsets offs(const int* off, int k) { Offsets o{}; o.k = k; for (int j = 0; j < k; j++) o.v[j] = off[j]; return o; }
    void splice(const float* in, float* out, int B, int tin, int cin, const int* off, int k) override {
        int tout = tin - (off[k - 1] - off[0]);
        k_splice<<<grid((size_t)B * tout * k * cin), 256>>>(in, out, B, tin, cin, offs(off, k));
    }
    void splice_back(const float* dout, float* din, int B, int tin, int cin, const int* off, int k) override {
        k_splice_back<<<grid((size_t)B * tin * cin), 256>>>(dout, din, B, tin, cin, offs(off, k));
    }
    void add_bias(float* y, const float* b, int rows, int c) override { k_add_bias<<<grid((size_t)rows * c), 256>>>(y, b, rows, c); }
    void bias_grad(const float* dy, float* db, int rows, int c) override {
        colsums(dy, nullptr, rows, c, false);
        k_add_double<<<blocks(c), 256>>>(db, _d1, c);
    }
    void relu(float* y, size_t n) override { k_relu<<<grid(n), 256>>>(y, n); }
    void relu_back(const float* y, float* dy, size_t n) override { k_relu_back<<<grid(n), 256>>>(y, dy, n); }

    void bn_train(const float* x, float* y, float* xhat, float* istd, const float* g, const float* b, float* rmean, float* rvar,
                  int rows, int c, float mom) override {
        colsums(x, nullptr, rows, c, true);
        k_bn_stats<<<blocks(c), 256>>>(_d1, _d2, _f1, istd, rmean, rvar, rows, c, mom);
        k_bn_apply<<<grid((size_t)rows * c), 256>>>(x, y, xhat, _f1, istd, g, b, rows, c);
    }
    void bn_infer(const float* x, float* y, const float* g, const float* b, const float* rmean, const float* rvar, int rows, int c) override {
        cols(2 * c);
        float* is = _f1 + c;
        k_bn_infer_stats<<<blocks(c), 256>>>(rmean, rvar, _f1, is, c);
        k_bn_apply<<<grid((size_t)rows * c), 256>>>(x, y, nullptr, _f1, is, g, b, rows, c);
    }
    void bn_back(const float* dy, const float* xhat, const float* istd, const float* g, float* dx, float* dg, float* db, int rows, int c) override {
        colsums(dy, xhat, rows, c, true);
        k_add_double<<<blocks(c), 256>>>(dg, _d2, c);
        k_add_double<<<blocks(c), 256>>>(db, _d1, c);
        k_bn_back<<<grid((size_t)rows * c), 256>>>(dy, xhat, istd, g, _d1, _d2, dx, rows, c);
    }
    void stats_pool(const float* in, float* out, int B, int T, int c) override { k_pool<<<blocks((size_t)B * c), 256>>>(in, out, B, T, c); }
    void stats_pool_back(const float* in, const float* out, const float* dout, float* din, int B, int T, int c) override {
        k_pool_back<<<grid((size_t)B * T * c), 256>>>(in, out, dout, din, B, T, c);
    }

    double am_softmax(const float* e, const float* W, const int* labels, int B, int E, int K, float s, float m, float* de, float* dW, int* right) override {
        if ((size_t)B != _amB || (size_t)K != _amK || (size_t)E != _amE) {
            for (float* p : {_u, _ulen, _wn, _wlen, _cos, _dcos, _du, _dwn, _loss}) if (p) cudaFree(p);
            if (_y) { cudaFree(_y); cudaFree(_right); }
            _u = alloc((size_t)B * E); _ulen = alloc(B); _wn = alloc((size_t)K * E); _wlen = alloc(K);
            _cos = alloc((size_t)B * K); _dcos = alloc((size_t)B * K); _du = alloc((size_t)B * E); _dwn = alloc((size_t)K * E); _loss = alloc(B);
            CK(cudaMalloc(&_y, B * sizeof(int)));
            CK(cudaMalloc(&_right, B * sizeof(int)));
            _amB = B; _amK = K; _amE = E;
        }
        CK(cudaMemcpy(_y, labels, B * sizeof(int), cudaMemcpyHostToDevice));
        k_rownorm<<<B, 256>>>(e, _u, _ulen, E);
        k_rownorm<<<K, 256>>>(W, _wn, _wlen, E);
        gemm(false, true, B, K, E, 1.0f, _u, _wn, 0.0f, _cos);
        k_am_softmax<<<B, 256>>>(_cos, _y, _dcos, _loss, _right, K, s, m, B);
        gemm(false, false, B, E, K, 1.0f, _dcos, _wn, 0.0f, _du);       // d u
        gemm(true, false, K, E, B, 1.0f, _dcos, _u, 0.0f, _dwn);        // d w-normalised
        k_rownorm_back<<<B, 256>>>(_u, _ulen, _du, de, E, 0);
        k_rownorm_back<<<K, 256>>>(_wn, _wlen, _dwn, dW, E, 1);
        std::vector<float> loss(B);
        std::vector<int> ok(B);
        CK(cudaMemcpy(loss.data(), _loss, B * sizeof(float), cudaMemcpyDeviceToHost));
        CK(cudaMemcpy(ok.data(), _right, B * sizeof(int), cudaMemcpyDeviceToHost));
        double sum = 0;
        int r = 0;
        for (int b = 0; b < B; b++) { sum += loss[b]; r += ok[b]; }
        if (right) *right = r;
        return sum / B;
    }

    void adam(float* p, const float* g, float* m, float* v, size_t n, float lr, float b1, float b2, float eps, float wd, int step) override {
        float c1 = (float)(1 - std::pow(b1, step)), c2 = (float)(1 - std::pow(b2, step));
        k_adam<<<grid(n), 256>>>(p, g, m, v, n, lr, b1, b2, eps, wd, c1, c2);
    }
    void mean_norm(float* x, int B, int T, int c) override { k_mean_norm<<<blocks((size_t)B * c), 256>>>(x, B, T, c); }
};

}  // namespace

Backend* cuda_backend() {
    static Cuda* cuda = nullptr;
    static bool tried = false;
    if (!tried) {
        tried = true;
        int n = 0;
        if (cudaGetDeviceCount(&n) == cudaSuccess && n > 0) cuda = new Cuda();
    }
    return cuda;
}
