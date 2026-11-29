// describer.dll: the home-built describer for the listener (P/Invoke from ClipStore.cs). The frame layers run on the
// NPU when the machine has one that takes them (npu.cpp, through DirectML, part of Windows); otherwise, and for the
// rest of the network, on the CPU, one thread. A clip goes through the same path as training and "describer prints":
// 16-bit samples, log mel features rounded to the stored byte, the network.
#include "backend.h"
#include "features.h"
#include "net.h"
#include "npu.h"

#include <cmath>
#include <cstdint>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <vector>

namespace {
struct Handle {
    Net* net = nullptr;
    std::unique_ptr<NpuFrames> npu;
    std::string device;     // what des_device reports
    Fbank fb;
    std::mutex gate;        // the network keeps its working buffers: one clip at a time
};
}  // namespace

// 2: des_load tries the NPU; des_load_on and des_device.
extern "C" __declspec(dllexport) int des_version() { return 2; }

// The model, or null when the file is missing or not a describer model. device: 0 the NPU when there is one that
// takes the network, else the CPU; 1 the CPU only.
extern "C" __declspec(dllexport) void* des_load_on(const wchar_t* path, int device) {
    std::string err;
    Net* n = Net::load(cpu_backend(), path, &err, true);
    if (!n) return nullptr;
    auto* h = new Handle;
    h->net = n;
    if (device == 0) {
        std::string why;
        h->npu = NpuFrames::open(*n, &why);
        h->device = h->npu ? "NPU (" + h->npu->adapter() + ")" : "CPU (NPU not used: " + why + ")";
    } else {
        h->device = "CPU";
    }
    return h;
}

extern "C" __declspec(dllexport) void* des_load(const wchar_t* path) { return des_load_on(path, 0); }

extern "C" __declspec(dllexport) int des_dim(void* handle) {
    return handle ? static_cast<Handle*>(handle)->net->config().embed : 0;
}

// Where the network runs, as text for the log, into buf (n bytes, always terminated). Returns the full length.
extern "C" __declspec(dllexport) int des_device(void* handle, char* buf, int n) {
    if (!handle) return 0;
    auto* h = static_cast<Handle*>(handle);
    std::lock_guard<std::mutex> g(h->gate);
    if (buf && n > 0) strncpy_s(buf, (size_t)n, h->device.c_str(), _TRUNCATE);
    return (int)h->device.size();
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
    int E = h->net->config().embed;
    std::vector<float> print(E);
    if (!embed_clip(h->net, h->npu.get(), feats, T, print.data()) && h->npu) {
        // The NPU failed (the device was lost): the CPU from now on.
        h->npu.reset();
        h->device = "CPU (the NPU failed)";
    }
    double len = 0;
    for (float v : print) len += (double)v * v;
    len = std::sqrt(len) + 1e-12;
    for (int i = 0; i < E; i++) out[i] = (float)(print[i] / len);
    return 1;
}

extern "C" __declspec(dllexport) void des_close(void* handle) {
    auto* h = static_cast<Handle*>(handle);
    if (!h) return;
    h->npu.reset();
    delete h->net;
    delete h;
}
