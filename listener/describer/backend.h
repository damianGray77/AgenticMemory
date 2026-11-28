// The handful of operations the describer is made of, behind one interface so the same network code runs on the CPU
// (the reference the gradient checker proves) and on the graphics card. Every pointer is the backend's own memory.
// Activations are rows: [crops][frames][channels], row-major.
#pragma once
#include <cstddef>
#include <cstdint>

struct Backend {
    virtual ~Backend() = default;
    virtual const char* name() const = 0;
    virtual float* alloc(size_t n) = 0;                      // zeroed
    virtual void free(float* p) = 0;
    virtual void upload(float* dst, const float* src, size_t n) = 0;
    virtual void download(float* dst, const float* src, size_t n) = 0;
    virtual void zero(float* p, size_t n) = 0;
    virtual void sync() {}

    // C[M,N] = alpha * op(A) op(B) + beta * C, row-major; op(A) is [M,K] (A stored [K,M] when ta), op(B) is [K,N]
    // (B stored [N,K] when tb).
    virtual void gemm(bool ta, bool tb, int M, int N, int K, float alpha, const float* A, const float* B, float beta, float* C) = 0;

    // out[b][t][j*cin + c] = in[b][t + off[j] - off[0]][c], t < tout = tin - (off[k-1] - off[0]); offsets ascending.
    virtual void splice(const float* in, float* out, int B, int tin, int cin, const int* off, int k) = 0;
    virtual void splice_back(const float* dout, float* din, int B, int tin, int cin, const int* off, int k) = 0;   // din += ...

    virtual void add_bias(float* y, const float* b, int rows, int cols) = 0;
    virtual void bias_grad(const float* dy, float* db, int rows, int cols) = 0;                                  // db += column sums
    virtual void relu(float* y, size_t n) = 0;
    virtual void relu_back(const float* y, float* dy, size_t n) = 0;                                             // dy *= y > 0

    // Batch normalisation over rows, per column. Training: batch statistics, saving xhat and 1/std, and folding
    // them into the running ones (momentum). Inference: the running statistics.
    virtual void bn_train(const float* x, float* y, float* xhat, float* istd, const float* gamma, const float* beta,
                          float* rmean, float* rvar, int rows, int cols, float momentum) = 0;
    virtual void bn_infer(const float* x, float* y, const float* gamma, const float* beta, const float* rmean,
                          const float* rvar, int rows, int cols) = 0;
    // dx = ..., dgamma += ..., dbeta += ...
    virtual void bn_back(const float* dy, const float* xhat, const float* istd, const float* gamma, float* dx,
                         float* dgamma, float* dbeta, int rows, int cols) = 0;

    // Per crop: out[b] = [mean over t, std over t] of in[b][t][c] (2*c values).
    virtual void stats_pool(const float* in, float* out, int B, int T, int c) = 0;
    virtual void stats_pool_back(const float* in, const float* out, const float* dout, float* din, int B, int T, int c) = 0;

    // Additive-margin softmax on length-normalised embeddings e[B,E] and class weights W[K,E]: logits
    // s * (cos - m [k == y]). Returns the mean loss and the number right; writes de and adds to dW.
    virtual double am_softmax(const float* e, const float* W, const int* labels, int B, int E, int K, float s, float m,
                              float* de, float* dW, int* right) = 0;

    // Adam with decoupled weight decay: p -= lr * (mhat / (sqrt(vhat) + eps) + wd * p).
    virtual void adam(float* p, const float* g, float* m, float* v, size_t n, float lr, float b1, float b2, float eps,
                      float wd, int step) = 0;

    // Subtract each crop's mean per channel (cepstral mean normalisation, on log energies).
    virtual void mean_norm(float* x, int B, int T, int c) = 0;
};

Backend* cpu_backend();
Backend* cuda_backend();    // nullptr when there is no usable graphics card
