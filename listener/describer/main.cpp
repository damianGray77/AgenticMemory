// describer.exe: the home-built voice describer's tools. Commands:
//   flac-test <dir> [n]          decode up to n FLAC files under dir and check each against its stored MD5
//   fbank-test                   the feature front end on a test tone
//   prep <dir> <out> [threads]   decode a collection and write its feature store <out>.feat / <out>.tsv
//   gradcheck [gpu]              every gradient against finite differences, on a tiny network
//   compare                      the graphics card backend against the CPU one, on one training step
//   prints <model> <list> <out> [cpu|npu]  voiceprints for WAV clips: list lines "id<TAB>path", out lines "id<TAB>hex"
//                                (default the graphics card; npu: the frame layers on the NPU, the rest on the CPU)
//   noise-prep <list> <out>      a noise store from WAV clips (list as for prints), for training to mix in
//   train <store> <model> [key value]...
//       steps, batch, frames, lr, wd, channels, speakers, utterances, cpu (1 = train on the CPU),
//       pause-for <program.exe> (a program that pauses training while its window is in front; none by default),
//       noise <noise store> (mix it under the speech), noise-prob (share of crops mixed, default 0.7)
#include "prep.h"
#include "train.h"

int clip_prints(Backend* be, const wchar_t* model, const wchar_t* list, const wchar_t* out, bool npu);
int noise_prep(const wchar_t* list, const wchar_t* out);

#include <cstdio>
#include <cstdlib>
#include <cwchar>
#include <thread>

int wmain(int argc, wchar_t** argv) {
    if (argc < 2) { fprintf(stderr, "usage: describer <flac-test|fbank-test|prep|gradcheck|compare|train> ...\n"); return 2; }
    const wchar_t* cmd = argv[1];
    if (!wcscmp(cmd, L"flac-test") && argc >= 3) return flac_test(argv[2], argc >= 4 ? _wtoi(argv[3]) : 100);
    if (!wcscmp(cmd, L"fbank-test")) return fbank_test();
    if (!wcscmp(cmd, L"prep") && argc >= 4) {
        int threads = argc >= 5 ? _wtoi(argv[4]) : (int)std::thread::hardware_concurrency();
        return prep(argv[2], argv[3], threads > 0 ? threads : 4);
    }
    if (!wcscmp(cmd, L"gradcheck")) {
        Backend* be = argc >= 3 && !wcscmp(argv[2], L"gpu") ? cuda_backend() : cpu_backend();
        if (!be) { fprintf(stderr, "no graphics card backend\n"); return 1; }
        printf("backend %s\n", be->name());
        return gradcheck(be, true);
    }
    if (!wcscmp(cmd, L"compare")) return compare_backends();
    if (!wcscmp(cmd, L"noise-prep") && argc >= 4) return noise_prep(argv[2], argv[3]);
    if (!wcscmp(cmd, L"prints") && argc >= 5) {
        bool npu = argc >= 6 && !wcscmp(argv[5], L"npu");
        Backend* be = argc >= 6 && (npu || !wcscmp(argv[5], L"cpu")) ? cpu_backend() : cuda_backend();
        return clip_prints(be ? be : cpu_backend(), argv[2], argv[3], argv[4], npu);
    }
    if (!wcscmp(cmd, L"train") && argc >= 4) {
        TrainOptions o;
        o.store = argv[2];
        o.out = argv[3];
        for (int i = 4; i + 1 < argc; i += 2) {
            const wchar_t* k = argv[i];
            const wchar_t* v = argv[i + 1];
            if (!wcscmp(k, L"steps")) o.steps = _wtoi(v);
            else if (!wcscmp(k, L"batch")) o.batch = _wtoi(v);
            else if (!wcscmp(k, L"frames")) o.frames = _wtoi(v);
            else if (!wcscmp(k, L"lr")) o.lr = (float)_wtof(v);
            else if (!wcscmp(k, L"wd")) o.wd = (float)_wtof(v);
            else if (!wcscmp(k, L"channels")) o.channels = _wtoi(v);
            else if (!wcscmp(k, L"speakers")) o.speakers = _wtoi(v);
            else if (!wcscmp(k, L"utterances")) o.utterances = _wtoi(v);
            else if (!wcscmp(k, L"cpu")) o.gpu = _wtoi(v) == 0;
            else if (!wcscmp(k, L"pause-for")) o.pauseFor.push_back(v);
            else if (!wcscmp(k, L"noise")) o.noise = v;
            else if (!wcscmp(k, L"noise-prob")) o.noiseProb = (float)_wtof(v);
            else { fwprintf(stderr, L"unknown option %ls\n", k); return 2; }
        }
        return train(o);
    }
    fprintf(stderr, "unknown command or missing arguments\n");
    return 2;
}
