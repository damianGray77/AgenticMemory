#pragma once
#include "backend.h"

#include <string>
#include <vector>

int gradcheck(Backend* be, bool verbose);
int compare_backends();
struct TrainOptions {
    const wchar_t* store = nullptr;     // feature store base path (<store>.feat / <store>.tsv)
    const wchar_t* out = nullptr;       // model path; checkpoints go beside it
    int steps = 20000;
    int batch = 128;
    int frames = 200;                   // 2 s crops
    float lr = 2e-3f;
    float wd = 1e-4f;
    int channels = 512;
    int speakers = 0;                   // 0: all; otherwise the first n (a quick run)
    int utterances = 0;                 // 0: all; otherwise at most n per speaker (the overfit test)
    bool gpu = true;
    const wchar_t* noise = nullptr;     // noise store mixed under the speech (the room's own sounds)
    float noiseProb = 0.7f;
    std::vector<std::wstring> pauseFor;   // programs (pause-for) that pause training while their window is in front; none by default
};
int train(const TrainOptions& o);
