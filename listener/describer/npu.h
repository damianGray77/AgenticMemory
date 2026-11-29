// The describer's five frame layers on the NPU, through DirectML (part of Windows: d3d12, dxcore, DirectML, all
// loaded from System32 and only when asked for). The layers are dilated one-dimensional convolutions with ReLU and
// inference batch normalisation, compiled once into one float16 graph per chunk size (the Intel NPU takes float16
// graphs, not float32 and not single operators). Everything around them -- features, mean normalisation, pooling
// and the embedding layer -- stays on the CPU (Net::embed_tail). Clips longer than a chunk go through in chunks
// that overlap by the layers' receptive field, so every output frame is computed exactly as from the whole clip.
#pragma once
#include "net.h"

#include <memory>
#include <string>

class NpuFrames {
public:
    // The frame layers of net on the machine's NPU, or null with the reason in *why (no NPU, no DirectML, or the
    // driver refused the graph).
    static std::unique_ptr<NpuFrames> open(const Net& net, std::string* why);
    ~NpuFrames();

    // y5 [T - receptive, pool]: the last frame layer's output for mean-normalised features x [T, kBands].
    // False when the device failed (the caller then uses the CPU).
    bool run(const float* x, int T, float* y5);

    const std::string& adapter() const;     // the device's name, for the log

    struct Impl;
private:
    explicit NpuFrames(Impl* impl);
    Impl* _impl;
};

// The voiceprint (not yet unit length) of one clip's features [T, kBands]: on the NPU when npu is given and works,
// else on net's own backend. feats is changed (mean normalisation). Returns whether the NPU made it.
bool embed_clip(Net* net, NpuFrames* npu, std::vector<float>& feats, int T, float* print);
