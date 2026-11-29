// The describer network: a time-delay network over log mel frames (each layer one matrix multiply on spliced
// frames, then ReLU and batch normalisation), mean-and-spread pooling over time, and one layer to the 256-number
// voiceprint. Trained with an additive-margin softmax over the training speakers, so voiceprints compare by cosine.
#pragma once
#include "backend.h"

#include <cstdio>
#include <random>
#include <string>
#include <vector>

struct NetConfig {
    int channels = 512;     // frame layers
    int pool = 1536;        // the last frame layer, pooled
    int embed = 256;        // the voiceprint
    int classes = 0;        // training speakers
};

struct Param {
    float* p = nullptr;
    float* g = nullptr;
    float* m = nullptr;
    float* v = nullptr;
    size_t n = 0;
    bool decay = true;      // weight decay (not for biases and normalisation)
};

class Net {
public:
    // inference: prints only. No gradients, optimiser state or classifier; the activations share two buffers
    // and are freed after each print. forward_loss, backward, zero_grads, step and save must not be called.
    Net(Backend* be, const NetConfig& cfg, uint32_t seed, bool inference = false);
    ~Net();

    // Training step pieces. x: [B, T, kBands] in the backend's memory (mean normalised in place).
    double forward_loss(float* x, const int* labels, int B, int T, bool train, int* right);
    void backward();
    void zero_grads();
    void step(float lr, float wd, int t);

    // Voiceprints [B, embed] for B crops of T frames (inference statistics); x is changed (mean normalisation).
    void embed(float* x, int B, int T, float* out);

    // For running the frame layers elsewhere (npu.cpp): each of the five frame layers' splice offsets, sizes and
    // weights as host copies. W is [out, k * in] (row o: the k spliced frames' inputs in turn), then the inference
    // batch normalisation (running mean, running variance, gamma, beta; epsilon 1e-5). Applied after ReLU.
    struct FrameLayer {
        std::vector<int> off;
        int in = 0, out = 0;
        std::vector<float> W, b, mean, var, gamma, beta;
    };
    std::vector<FrameLayer> frame_layers() const;
    // The rest of embed, from the last frame layer's output y5 [tout, pool] (host): pooling and the embedding layer.
    void embed_tail(const float* y5, int tout, float* out);

    bool save(const wchar_t* path) const;
    static Net* load(Backend* be, const wchar_t* path, std::string* error, bool inference = false);

    std::vector<Param>& params() { return _params; }
    Backend* backend() const { return _be; }
    const NetConfig& config() const { return _cfg; }
    int receptive() const { return 14; }    // frames consumed by the splices (2+2+2+2+3+3)
    float margin = 0.2f, scale = 30.0f;

private:
    struct Layer {
        std::vector<int> off;
        int in = 0, out = 0;
        Param *W = nullptr, *b = nullptr, *gamma = nullptr, *beta = nullptr;
        float* rmean = nullptr;
        float* rvar = nullptr;
        // per batch
        float* xs = nullptr;    // spliced input (nullptr: the input itself)
        float* z = nullptr;     // affine + ReLU
        float* xhat = nullptr;
        float* istd = nullptr;
        float* y = nullptr;     // output
        int tin = 0, tout = 0;
    };
    Param* add(size_t n, bool decay);
    void ensure(int B, int T);
    void layer_forward(Layer& L, const float* x, int B, bool train);
    void layer_backward(Layer& L, const float* x, float* dy, float* dx, int B);

    Backend* _be;
    NetConfig _cfg;
    bool _infer = false;
    std::vector<Param> _params;
    std::vector<Layer> _layers;     // five frame layers, then the embedding layer (no splice, no ReLU)
    Param* _cls = nullptr;          // classifier [classes, embed]
    int _B = 0, _T = 0;
    float* _pooled = nullptr;
    float* _dbuf[2] = {};           // gradient ping-pong, sized for the largest activation
    float* _dpool = nullptr;
    float* _demb = nullptr;
    int* _labels = nullptr;         // host copy (the loss runs where the backend says)
    float* _x = nullptr;
    std::vector<float*> _scratch;
};
