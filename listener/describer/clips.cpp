// Voiceprints for the listener's own clips (16-bit PCM WAV files), from a trained describer: the step that lets the
// home-built describer race the installed one on the same labelled clips.
#include "backend.h"
#include "features.h"
#include "net.h"
#include "npu.h"

#include <chrono>
#include <cmath>
#include <memory>
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

// Reads a 16-bit PCM mono WAV at 16 kHz into samples on the 16-bit scale.
static bool read_wav(const wchar_t* path, std::vector<float>* out, std::string* error) {
    FILE* f = _wfopen(path, L"rb");
    if (!f) { *error = "cannot open"; return false; }
    std::vector<uint8_t> b;
    _fseeki64(f, 0, SEEK_END);
    long long n = _ftelli64(f);
    _fseeki64(f, 0, SEEK_SET);
    b.resize(n > 0 ? (size_t)n : 0);
    size_t got = fread(b.data(), 1, b.size(), f);
    fclose(f);
    if (got != b.size() || b.size() < 12 || memcmp(b.data(), "RIFF", 4) || memcmp(b.data() + 8, "WAVE", 4)) { *error = "not a WAV file"; return false; }
    bool fmtOk = false;
    for (size_t at = 12; at + 8 <= b.size();) {
        uint32_t len;
        memcpy(&len, b.data() + at + 4, 4);
        const uint8_t* body = b.data() + at + 8;
        if (!memcmp(b.data() + at, "fmt ", 4) && len >= 16) {
            uint16_t format, channels, bits;
            uint32_t rate;
            memcpy(&format, body, 2);
            memcpy(&channels, body + 2, 2);
            memcpy(&rate, body + 4, 4);
            memcpy(&bits, body + 14, 2);
            fmtOk = format == 1 && channels == 1 && rate == (uint32_t)kRate && bits == 16;
            if (!fmtOk) { *error = "not 16 kHz mono 16-bit PCM"; return false; }
        } else if (!memcmp(b.data() + at, "data", 4) && fmtOk) {
            size_t count = std::min<size_t>(len, b.size() - at - 8) / 2;
            out->resize(count);
            for (size_t i = 0; i < count; i++) { int16_t s; memcpy(&s, body + 2 * i, 2); (*out)[i] = s; }
            return true;
        }
        at += 8 + len + (len & 1);
    }
    *error = "no audio data";
    return false;
}

// list: lines "id<TAB>wav path"; out: lines "id<TAB>hex of float32 unit voiceprint" (as voice_clips.voiceprint).
// npu: the frame layers on the NPU (npu.cpp), the rest on be.
int clip_prints(Backend* be, const wchar_t* model, const wchar_t* list, const wchar_t* outPath, bool npu) {
    std::string err;
    Net* net = Net::load(be, model, &err, true);
    if (!net) { fprintf(stderr, "%s\n", err.c_str()); return 1; }
    std::unique_ptr<NpuFrames> frames;
    if (npu) {
        auto t0 = std::chrono::steady_clock::now();
        frames = NpuFrames::open(*net, &err);
        if (!frames) { fprintf(stderr, "NPU: %s\n", err.c_str()); return 1; }
        printf("NPU: %s, graphs ready in %.1f s\n", frames->adapter().c_str(),
               std::chrono::duration<double>(std::chrono::steady_clock::now() - t0).count());
    }
    double busy = 0;
    int onNpu = 0;
    FILE* in = _wfopen(list, L"rb");
    FILE* out = _wfopen(outPath, L"wb");
    if (!in || !out) { fprintf(stderr, "cannot open the list or the output\n"); return 1; }
    Fbank fb;
    char line[2048];
    int done = 0, failed = 0;
    int E = net->config().embed;
    std::vector<float> samples, feats, print(E);
    while (fgets(line, sizeof line, in)) {
        char* tab = strchr(line, '\t');
        if (!tab) continue;
        *tab = 0;
        char* path = tab + 1;
        path[strcspn(path, "\r\n")] = 0;
        wchar_t wpath[1024];
        size_t conv = 0;
        mbstowcs_s(&conv, wpath, path, _TRUNCATE);
        if (!read_wav(wpath, &samples, &err)) { failed++; fprintf(stderr, "%s: %s\n", line, err.c_str()); continue; }
        feats.clear();
        int T = fb.compute(samples.data(), (int)samples.size(), &feats);
        if (T < net->receptive() + 2) { failed++; continue; }
        for (auto& v : feats) v = dequantise(quantise(v));     // exactly what training saw
        auto t0 = std::chrono::steady_clock::now();
        if (embed_clip(net, frames.get(), feats, T, print.data())) onNpu++;
        busy += std::chrono::duration<double>(std::chrono::steady_clock::now() - t0).count();
        double n = 0;
        for (float v : print) n += (double)v * v;
        n = std::sqrt(n) + 1e-12;
        fprintf(out, "%s\t", line);
        for (float v : print) {
            float u = (float)(v / n);
            uint8_t bytes[4];
            memcpy(bytes, &u, 4);
            for (uint8_t c : bytes) fprintf(out, "%02X", c);
        }
        fprintf(out, "\n");
        done++;
    }
    fclose(in);
    fclose(out);
    delete net;
    printf("%d voiceprints written, %d clips skipped; the network took %.1f ms a clip%s\n", done, failed,
           done ? 1000 * busy / done : 0.0, npu ? (std::string(", ") + std::to_string(onNpu) + " on the NPU").c_str() : "");
    frames.reset();
    return 0;
}

// A noise store from WAV clips (the room's own sounds): <out>.feat / <out>.tsv as prep writes for a collection, with
// the clip id in place of the speaker. Training mixes these under the collection's speech.
int noise_prep(const wchar_t* list, const wchar_t* outBase) {
    FILE* in = _wfopen(list, L"rb");
    std::wstring featPath = std::wstring(outBase) + L".feat", tsvPath = std::wstring(outBase) + L".tsv";
    FILE* ff = _wfopen(featPath.c_str(), L"wb");
    FILE* ft = _wfopen(tsvPath.c_str(), L"wb");
    if (!in || !ff || !ft) { fprintf(stderr, "cannot open the list or the outputs\n"); return 1; }
    Fbank fb;
    char line[2048];
    std::string err;
    std::vector<float> samples, feats;
    std::vector<uint8_t> q;
    unsigned long long offset = 0;
    int done = 0, failed = 0;
    while (fgets(line, sizeof line, in)) {
        char* tab = strchr(line, '\t');
        if (!tab) continue;
        *tab = 0;
        char* path = tab + 1;
        path[strcspn(path, "\r\n")] = 0;
        wchar_t wpath[1024];
        size_t conv = 0;
        mbstowcs_s(&conv, wpath, path, _TRUNCATE);
        if (!read_wav(wpath, &samples, &err)) { failed++; continue; }
        feats.clear();
        int T = fb.compute(samples.data(), (int)samples.size(), &feats);
        if (T < 10) { failed++; continue; }
        q.resize(feats.size());
        for (size_t i = 0; i < q.size(); i++) q[i] = quantise(feats[i]);
        fwrite(q.data(), 1, q.size(), ff);
        fprintf(ft, "noise-%s\t%s\t%llu\t%d\n", line, line, offset, T);
        offset += T;
        done++;
    }
    fclose(in);
    fclose(ff);
    fclose(ft);
    printf("%d noise clips, %llu frames (%.1f minutes); %d skipped\n", done, offset, offset / 6000.0, failed);
    return 0;
}
