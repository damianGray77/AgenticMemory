// describer.dll: the home-built describer for the listener (P/Invoke from ClipStore.cs). CPU only, one thread, no
// dependency beyond Windows: a voiceprint for one clip takes a fraction of a second. The clip goes through the same
// path as training and "describer prints": 16-bit samples, log mel features rounded to the stored byte, the network.
#include "backend.h"
#include "features.h"
#include "net.h"

#include <cmath>
#include <cstdint>
#include <mutex>
#include <string>
#include <vector>

namespace {
struct Handle {
    Net* net = nullptr;
    Fbank fb;
    std::mutex gate;    // the network keeps its working buffers: one clip at a time
};
}  // namespace

extern "C" __declspec(dllexport) int des_version() { return 1; }

// The model, or null when the file is missing or not a describer model.
extern "C" __declspec(dllexport) void* des_load(const wchar_t* path) {
    std::string err;
    Net* n = Net::load(cpu_backend(), path, &err);
    if (!n) return nullptr;
    auto* h = new Handle;
    h->net = n;
    return h;
}

extern "C" __declspec(dllexport) int des_dim(void* handle) {
    return handle ? static_cast<Handle*>(handle)->net->config().embed : 0;
}

// The unit voiceprint (des_dim floats) of n 16 kHz 16-bit samples. Returns 1, or 0 when the clip is too short.
extern "C" __declspec(dllexport) int des_embed(void* handle, const int16_t* pcm, int n, float* out) {
    if (!handle || !pcm || !out) return 0;
    auto* h = static_cast<Handle*>(handle);
    std::vector<float> samples(n > 0 ? n : 0), feats;
    for (int i = 0; i < n; i++) samples[i] = pcm[i];
    int T = h->fb.compute(samples.data(), n, &feats);
    if (T < h->net->receptive() + 2) return 0;
    for (auto& v : feats) v = dequantise(quantise(v));
    std::lock_guard<std::mutex> g(h->gate);
    Backend* be = cpu_backend();
    float* x = be->alloc(feats.size());
    be->upload(x, feats.data(), feats.size());
    int E = h->net->config().embed;
    std::vector<float> print(E);
    h->net->embed(x, 1, T, print.data());
    be->free(x);
    double len = 0;
    for (float v : print) len += (double)v * v;
    len = std::sqrt(len) + 1e-12;
    for (int i = 0; i < E; i++) out[i] = (float)(print[i] / len);
    return 1;
}

extern "C" __declspec(dllexport) void des_close(void* handle) {
    auto* h = static_cast<Handle*>(handle);
    if (!h) return;
    delete h->net;
    delete h;
}
