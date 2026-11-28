// Preparing a speech collection once: decode every FLAC file, check it against its stored MD5, compute the log mel
// features and write them, one byte per value, to <out>.feat with an index <out>.tsv (name, speaker, first frame,
// frame count). Training then reads features only and never touches audio again.
#include "flac.h"
#include "features.h"
#include "prep.h"

#include <algorithm>
#include <atomic>
#include <cstdio>
#include <filesystem>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

namespace fs = std::filesystem;

int flac_test(const wchar_t* dir, int limit) {
    std::vector<fs::path> files;
    for (auto& e : fs::recursive_directory_iterator(dir))
        if (e.is_regular_file() && e.path().extension() == L".flac") { files.push_back(e.path()); if ((int)files.size() >= limit) break; }
    int ok = 0, bad = 0, unchecked = 0;
    double seconds = 0;
    for (auto& f : files) {
        FlacAudio a;
        std::string err;
        bool checked = false;
        if (!flac_decode_file(f.c_str(), &a, &err)) { bad++; fwprintf(stderr, L"%ls: %hs\n", f.c_str(), err.c_str()); continue; }
        if (!flac_check(a, &checked)) { bad++; fwprintf(stderr, L"%ls: MD5 differs\n", f.c_str()); continue; }
        if (!checked) unchecked++;
        ok++;
        seconds += (double)a.frames / a.rate;
    }
    printf("%d decoded and matched their MD5, %d failed, %d had no MD5; %.1f minutes of audio\n", ok, bad, unchecked, seconds / 60);
    return bad == 0 && ok > 0 ? 0 : 1;
}

int prep(const wchar_t* dir, const wchar_t* out, int threads) {
    std::vector<fs::path> files;
    for (auto& e : fs::recursive_directory_iterator(dir))
        if (e.is_regular_file() && e.path().extension() == L".flac") files.push_back(e.path());
    std::sort(files.begin(), files.end());
    printf("%zu files\n", files.size());
    std::vector<std::vector<uint8_t>> feats(files.size());
    std::atomic<size_t> next{0};
    std::atomic<int> bad{0};
    std::mutex logGate;
    auto work = [&] {
        Fbank fb;
        std::vector<float> samples, f;
        for (size_t i; (i = next++) < files.size();) {
            FlacAudio a;
            std::string err;
            bool checked = false;
            if (!flac_decode_file(files[i].c_str(), &a, &err) || !flac_check(a, &checked) || a.rate != kRate || a.channels != 1) {
                bad++;
                std::lock_guard<std::mutex> g(logGate);
                fwprintf(stderr, L"skipped %ls: %hs\n", files[i].c_str(), err.empty() ? "MD5, rate or channels" : err.c_str());
                continue;
            }
            int shift = a.bits > 16 ? (int)a.bits - 16 : 0;
            float scale = a.bits < 16 ? (float)(1 << (16 - a.bits)) : 1.0f;
            samples.resize(a.samples.size());
            for (size_t k = 0; k < samples.size(); k++) samples[k] = (float)(a.samples[k] >> shift) * scale;
            f.clear();
            int frames = fb.compute(samples.data(), (int)samples.size(), &f);
            auto& q = feats[i];
            q.resize((size_t)frames * kBands);
            for (size_t k = 0; k < q.size(); k++) q[k] = quantise(f[k]);
            if (i % 2000 == 0) { std::lock_guard<std::mutex> g(logGate); printf("  %zu / %zu\n", i, files.size()); fflush(stdout); }
        }
    };
    std::vector<std::thread> pool;
    for (int t = 0; t < threads; t++) pool.emplace_back(work);
    for (auto& t : pool) t.join();

    std::wstring featPath = std::wstring(out) + L".feat", tsvPath = std::wstring(out) + L".tsv";
    FILE* ff = _wfopen(featPath.c_str(), L"wb");
    FILE* ft = _wfopen(tsvPath.c_str(), L"wb");
    if (!ff || !ft) { fprintf(stderr, "cannot write the feature store\n"); return 1; }
    uint64_t offset = 0, clipped = 0, values = 0;
    for (size_t i = 0; i < files.size(); i++) {
        auto& q = feats[i];
        if (q.empty()) continue;
        fwrite(q.data(), 1, q.size(), ff);
        for (uint8_t v : q) clipped += v == 255 || v == 0;
        values += q.size();
        std::string name = files[i].stem().string();
        std::string speaker = name.substr(0, name.find('-'));
        uint64_t frames = q.size() / kBands;
        fprintf(ft, "%s\t%s\t%llu\t%llu\n", name.c_str(), speaker.c_str(), (unsigned long long)offset, (unsigned long long)frames);
        offset += frames;
    }
    fclose(ff);
    fclose(ft);
    printf("%llu frames (%.1f hours) written; %d files skipped; %.4f%% of values at the ends of the byte range\n",
           (unsigned long long)offset, offset / 360000.0, bad.load(), values ? 100.0 * clipped / values : 0.0);
    return bad == 0 ? 0 : 2;
}

int fbank_test() {
    // A 1 kHz tone must peak in the band whose centre is nearest 1 kHz, and its level must sit inside the byte range.
    Fbank fb;
    std::vector<float> s(kRate), f;
    for (int i = 0; i < kRate; i++) s[i] = 10000.0f * (float)std::sin(2 * 3.14159265358979 * 1000.0 * i / kRate);
    int frames = fb.compute(s.data(), (int)s.size(), &f);
    int best = 0, nearest = 0;
    for (int b = 0; b < kBands; b++) {
        if (f[(size_t)50 * kBands + b] > f[(size_t)50 * kBands + best]) best = b;
        if (std::fabs(fb.centre(b) - 1000) < std::fabs(fb.centre(nearest) - 1000)) nearest = b;
    }
    float peak = f[(size_t)50 * kBands + best];
    printf("%d frames for 1 s (expect 98); 1 kHz peaks in band %d (centre %.0f Hz), nearest band %d; peak %.2f, stored as %d\n",
           frames, best, fb.centre(best), nearest, peak, quantise(peak));
    bool ok = frames == 98 && std::abs(best - nearest) <= 1 && quantise(peak) > 0 && quantise(peak) < 255;
    printf(ok ? "fbank test passed\n" : "fbank test FAILED\n");
    return ok ? 0 : 1;
}
