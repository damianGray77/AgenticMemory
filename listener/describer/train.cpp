// Training the describer, and the checks that come before any long run. See train.h.
#include "train.h"
#include "features.h"
#include "net.h"

#include <windows.h>


#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <map>
#include <random>
#include <string>
#include <vector>

namespace {

double loss_of(Net& n, Backend* be, const std::vector<float>& x, float* dx, const std::vector<int>& y, int B, int T) {
    be->upload(dx, x.data(), x.size());
    return n.forward_loss(dx, y.data(), B, T, true, nullptr);
}

}  // namespace

// Every parameter's gradient against central differences of the loss, on a tiny network.
int gradcheck(Backend* be, bool verbose) {
    NetConfig cfg;
    cfg.channels = 8;
    cfg.pool = 12;
    cfg.embed = 6;
    cfg.classes = 5;
    Net n(be, cfg, 7);
    n.margin = 0.2f;
    n.scale = 4.0f;     // a softer loss than training uses, so differences are well above rounding
    int B = 6, T = 26;
    std::mt19937 rng(3);
    std::normal_distribution<float> nd(0, 1);
    std::vector<float> x((size_t)B * T * kBands);
    for (auto& v : x) v = nd(rng) * 2.0f;
    std::vector<int> y = {0, 1, 2, 3, 4, 1};
    float* dx = be->alloc(x.size());
    n.zero_grads();
    loss_of(n, be, x, dx, y, B, T);
    n.backward();
    std::vector<std::vector<float>> grads;
    for (auto& q : n.params()) { grads.emplace_back(q.n); be->download(grads.back().data(), q.g, q.n); }
    int checked = 0, bad = 0;
    double worst = 0;
    const char* names[] = {"W", "b", "gamma", "beta"};
    for (size_t pi = 0; pi < n.params().size(); pi++) {
        Param& q = n.params()[pi];
        std::vector<float> p(q.n);
        const std::vector<float>& g = grads[pi];
        be->download(p.data(), q.p, q.n);
        std::uniform_int_distribution<size_t> pick(0, q.n - 1);
        int localBad = 0;
        double localWorst = 0;
        for (int s = 0; s < 8; s++) {
            size_t i = pick(rng);
            auto diff = [&](float h) {
                float keep = p[i];
                p[i] = keep + h; be->upload(q.p, p.data(), q.n);
                double up = loss_of(n, be, x, dx, y, B, T);
                p[i] = keep - h; be->upload(q.p, p.data(), q.n);
                double down = loss_of(n, be, x, dx, y, B, T);
                p[i] = keep; be->upload(q.p, p.data(), q.n);
                return (up - down) / (2 * h);
            };
            double num = diff(1e-2f), ana = g[i];
            double err = std::fabs(num - ana) / std::max(1e-3, std::fabs(num) + std::fabs(ana));
            if (err > 0.05) {
                // A ReLU kink inside the probe spoils a difference; a smaller probe tells a kink from a real mistake.
                double fine = diff(1e-3f);
                double errFine = std::fabs(fine - ana) / std::max(1e-3, std::fabs(fine) + std::fabs(ana));
                if (verbose) printf("    #%zu analytic %.6f, difference %.6f (h 0.01) %.6f (h 0.001)\n", i, ana, num, fine);
                err = std::min(err, errFine);
            }
            checked++;
            if (err > 0.05) { bad++; localBad++; }
            localWorst = std::max(localWorst, err);
        }
        worst = std::max(worst, localWorst);
        size_t layer = pi / 4;
        if (pi + 1 == n.params().size()) printf("  classifier        worst relative error %.2e%s\n", localWorst, localBad ? "  <-- off" : "");
        else printf("  layer %zu %-8s worst relative error %.2e%s\n", layer + 1, names[pi % 4], localWorst, localBad ? "  <-- off" : "");
    }
    be->free(dx);
    printf("%d of %d gradients off by more than 5%% (worst %.2e)\n", bad, checked, worst);
    // A ReLU kink between the two probes can spoil one difference; more than a couple means a real mistake.
    bool ok = bad <= 2;
    printf(ok ? "gradient check passed\n" : "gradient check FAILED\n");
    return ok ? 0 : 1;
}

// One forward and backward on the CPU and on the graphics card from the same weights and input: every gradient must agree.
int compare_backends() {
    Backend* gpu = cuda_backend();
    if (!gpu) { printf("no graphics card backend\n"); return 1; }
    Backend* cpu = cpu_backend();
    NetConfig cfg;
    cfg.channels = 64;
    cfg.pool = 96;
    cfg.embed = 32;
    cfg.classes = 20;
    Net a(cpu, cfg, 11), b(gpu, cfg, 11);
    int B = 8, T = 60;
    std::mt19937 rng(5);
    std::normal_distribution<float> nd(0, 1);
    std::vector<float> x((size_t)B * T * kBands);
    for (auto& v : x) v = nd(rng) * 3.0f;
    std::vector<int> y(B);
    for (int i = 0; i < B; i++) y[i] = i % cfg.classes;
    float* xa = cpu->alloc(x.size());
    float* xb = gpu->alloc(x.size());
    cpu->upload(xa, x.data(), x.size());
    gpu->upload(xb, x.data(), x.size());
    a.zero_grads();
    b.zero_grads();
    double la = a.forward_loss(xa, y.data(), B, T, true, nullptr);
    double lb = b.forward_loss(xb, y.data(), B, T, true, nullptr);
    a.backward();
    b.backward();
    gpu->sync();
    printf("loss cpu %.6f gpu %.6f\n", la, lb);
    double worst = 0;
    std::vector<double> nums, dens;
    double total = 0;
    for (size_t i = 0; i < a.params().size(); i++) {
        auto& pa = a.params()[i];
        auto& pb = b.params()[i];
        std::vector<float> ga(pa.n), gb(pb.n);
        cpu->download(ga.data(), pa.g, pa.n);
        gpu->download(gb.data(), pb.g, pb.n);
        double num = 0, den = 0;
        for (size_t k = 0; k < pa.n; k++) { num += (ga[k] - gb[k]) * (double)(ga[k] - gb[k]); den += (double)ga[k] * ga[k]; }
        nums.push_back(num);
        dens.push_back(den);
        total += den;
    }
    for (size_t i = 0; i < nums.size(); i++) {
        size_t n = a.params()[i].n;
        double num = nums[i], den = dens[i];
        // Gradients that are zero in theory (a bias just before batch normalisation) are rounding noise on both
        // sides: measure each against a thousandth of the whole gradient as a floor, not only against its own size.
        double rel = std::sqrt(num) / std::max(std::sqrt(den), 1e-3 * std::sqrt(total));
        if (rel > 1e-3) printf("  param %zu (layer %zu, kind %zu, %zu values): relative difference %.2e, cpu norm %.3e\n", i, i / 4 + 1, i % 4, n, rel, std::sqrt(den));
        worst = std::max(worst, rel);
    }
    cpu->free(xa);
    gpu->free(xb);
    bool ok = std::fabs(la - lb) < 1e-3 * std::max(1.0, std::fabs(la)) && worst < 1e-3;
    printf("largest relative gradient difference %.2e\n%s\n", worst, ok ? "backends agree" : "backends DIFFER");
    return ok ? 0 : 1;
}

namespace {

struct Utt {
    uint64_t offset;
    uint32_t frames;
    int speaker;
};

struct Store {
    std::vector<Utt> train, held;
    std::vector<std::vector<int>> bySpeaker;    // indexes into train
    std::vector<std::string> names;

    bool load(const wchar_t* base, int maxSpeakers, int maxUtts, int minFrames) {
        std::wstring tsv = std::wstring(base) + L".tsv", featPath = std::wstring(base) + L".feat";
        FILE* f = _wfopen(tsv.c_str(), L"rb");
        if (!f) return false;
        char line[512];
        std::map<std::string, int> ids;
        std::map<int, int> count;
        while (fgets(line, sizeof line, f)) {
            char name[256], spk[64];
            unsigned long long off, frames;
            if (sscanf(line, "%255s %63s %llu %llu", name, spk, &off, &frames) != 4) continue;
            if (frames < (unsigned long long)minFrames) continue;
            auto it = ids.find(spk);
            if (it == ids.end()) {
                if (maxSpeakers && (int)ids.size() >= maxSpeakers) continue;
                it = ids.emplace(spk, (int)ids.size()).first;
                names.push_back(spk);
            }
            int s = it->second;
            int nth = count[s]++;
            if (maxUtts && nth >= maxUtts) continue;
            Utt u{off, (uint32_t)frames, s};
            // Every 20th utterance of each speaker is held out to measure how well unseen recordings are named.
            if (!maxUtts && nth % 20 == 10) held.push_back(u); else train.push_back(u);
        }
        fclose(f);
        bySpeaker.assign(names.size(), {});
        for (int i = 0; i < (int)train.size(); i++) bySpeaker[train[i].speaker].push_back(i);
        uint64_t need = 0;
        for (auto& u : train) need = std::max(need, (u.offset + u.frames) * kBands);
        for (auto& u : held) need = std::max(need, (u.offset + u.frames) * kBands);
        // Mapped, not read in: Windows pages in what training touches and takes it back when other programs need
        // the memory, so the 960-hour store (28 GB) never crowds the machine.
        file = CreateFileW(featPath.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_FLAG_RANDOM_ACCESS, nullptr);
        if (file == INVALID_HANDLE_VALUE) return false;
        LARGE_INTEGER size;
        if (!GetFileSizeEx(file, &size) || (uint64_t)size.QuadPart < need) return false;
        map = CreateFileMappingW(file, nullptr, PAGE_READONLY, 0, 0, nullptr);
        if (!map) return false;
        data = (const uint8_t*)MapViewOfFile(map, FILE_MAP_READ, 0, 0, 0);
        return data != nullptr;
    }
    ~Store() {
        if (data) UnmapViewOfFile(data);
        if (map) CloseHandle(map);
        if (file != INVALID_HANDLE_VALUE) CloseHandle(file);
    }
    const uint8_t* data = nullptr;
    HANDLE file = INVALID_HANDLE_VALUE;
    HANDLE map = nullptr;
};

void fill(const Store& st, const Utt& u, int start, int T, float* dst) {
    const uint8_t* s = st.data + (u.offset + start) * kBands;
    for (size_t i = 0; i < (size_t)T * kBands; i++) dst[i] = dequantise(s[i]);
}

// Mixes room noise under a crop of speech at a random signal-to-noise ratio, on log band energies: energies add, so
// mixed = log(exp(speech) + exp(noise + gain)). The noise is a run of random clips from the noise store.
void mix_noise(const Store& noise, std::mt19937_64& rng, float* x, int T, std::vector<float>& n) {
    n.resize((size_t)T * kBands);
    int t = 0;
    while (t < T) {
        const Utt& u = noise.train[rng() % noise.train.size()];
        int start = t == 0 ? (int)(rng() % u.frames) : 0;
        int take = std::min<int>((int)u.frames - start, T - t);
        fill(noise, u, start, take, n.data() + (size_t)t * kBands);
        t += take;
    }
    auto logsum = [&](const float* v) {
        float mx = -1e30f;
        for (int i = 0; i < T * kBands; i++) mx = std::max(mx, v[i]);
        double s = 0;
        for (int i = 0; i < T * kBands; i++) s += std::exp((double)v[i] - mx);
        return mx + std::log(s);
    };
    std::uniform_real_distribution<double> snr(0.0, 15.0);
    double gain = logsum(x) - logsum(n.data()) - snr(rng) * std::log(10.0) / 10.0;
    for (int i = 0; i < T * kBands; i++) {
        double a = x[i], b = n[i] + gain, hi = std::max(a, b);
        x[i] = (float)(hi + std::log1p(std::exp(-std::fabs(a - b))));
    }
}

}  // namespace

// True while the window in front belongs to one of the named programs (a game being played): training then waits,
// so it never costs a frame. A game left open behind other windows does not hold training up.
bool game_running(const std::vector<std::wstring>& names, std::wstring* which) {
    HWND w = GetForegroundWindow();
    DWORD pid = 0;
    if (!w || !GetWindowThreadProcessId(w, &pid) || !pid) return false;
    HANDLE h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
    if (!h) return false;
    wchar_t path[MAX_PATH];
    DWORD len = MAX_PATH;
    bool found = false;
    if (QueryFullProcessImageNameW(h, 0, path, &len)) {
        const wchar_t* exe = wcsrchr(path, L'\\');
        exe = exe ? exe + 1 : path;
        for (auto& n : names) if (!_wcsicmp(exe, n.c_str())) { found = true; *which = n; }
    }
    CloseHandle(h);
    return found;
}

int train(const TrainOptions& o) {
    SetPriorityClass(GetCurrentProcess(), BELOW_NORMAL_PRIORITY_CLASS);
    Backend* be = o.gpu ? cuda_backend() : nullptr;
    if (!be) { if (o.gpu) printf("no graphics card: training on the CPU\n"); be = cpu_backend(); }
    Store st;
    if (!st.load(o.store, o.speakers, o.utterances, o.frames)) { fprintf(stderr, "cannot read the feature store\n"); return 1; }
    Store noise;
    if (o.noise && !noise.load(o.noise, 0, 0, 10)) { fprintf(stderr, "cannot read the noise store\n"); return 1; }
    if (o.noise) printf("noise: %zu clips mixed under %.0f%% of crops\n", noise.train.size(), 100 * o.noiseProb);
    std::vector<float> noiseBuf;
    std::uniform_real_distribution<double> coin(0.0, 1.0);
    int K = (int)st.names.size();
    printf("%d speakers, %zu training and %zu held-out utterances, backend %s\n", K, st.train.size(), st.held.size(), be->name());
    NetConfig cfg;
    cfg.channels = o.channels;
    cfg.pool = 3 * o.channels;
    cfg.embed = 256;
    cfg.classes = K;
    Net net(be, cfg, 1);
    int B = o.batch, T = o.frames;
    std::vector<float> host((size_t)B * T * kBands);
    std::vector<int> labels(B);
    float* x = be->alloc(host.size());
    std::mt19937_64 rng(42);
    auto t0 = std::chrono::steady_clock::now();
    double lossSum = 0;
    int rightSum = 0, seen = 0;
    std::wstring ckpt = std::wstring(o.out) + L".ckpt";
    int warm = std::min(1000, o.steps / 10);
    for (int step = 1; step <= o.steps; step++) {
        for (int b = 0; b < B; b++) {
            int s = (int)(rng() % K);
            const auto& list = st.bySpeaker[s];
            const Utt& u = st.train[list[rng() % list.size()]];
            int start = (int)(rng() % (u.frames - T + 1));
            fill(st, u, start, T, host.data() + (size_t)b * T * kBands);
            if (o.noise && coin(rng) < o.noiseProb) mix_noise(noise, rng, host.data() + (size_t)b * T * kBands, T, noiseBuf);
            labels[b] = s;
        }
        be->upload(x, host.data(), host.size());
        // Warm up, then cosine decay to a twentieth. The margin grows in over the first fifth, so early training
        // is not fighting it.
        float lr = step <= warm ? o.lr * step / warm
                                : o.lr * (0.05f + 0.95f * 0.5f * (1 + (float)std::cos(3.14159265 * (step - warm) / (o.steps - warm))));
        net.margin = 0.2f * std::min(1.0f, step / (0.2f * o.steps));
        net.zero_grads();
        int right = 0;
        lossSum += net.forward_loss(x, labels.data(), B, T, true, &right);
        rightSum += right;
        seen += B;
        net.backward();
        net.step(lr, o.wd, step);
        if (step % 100 == 1) {      // before the first step too, so a game already in front is never disturbed
            std::wstring game;
            if (game_running(o.pauseFor, &game)) {
                be->sync();
                net.save(ckpt.c_str());
                printf("paused at step %d while %ls runs\n", step, game.c_str());
                fflush(stdout);
                auto p0 = std::chrono::steady_clock::now();
                while (game_running(o.pauseFor, &game)) Sleep(30000);
                t0 += std::chrono::steady_clock::now() - p0;     // the pause is not training time
                printf("resumed\n");
                fflush(stdout);
            }
        }
        if (step % 100 == 0 || step == o.steps) {
            be->sync();
            double secs = std::chrono::duration<double>(std::chrono::steady_clock::now() - t0).count();
            printf("step %6d  loss %.3f  train named %5.1f%%  lr %.2e  margin %.2f  %.0f ms/step\n", step, lossSum / 100,
                   100.0 * rightSum / seen, lr, net.margin, 1000 * secs / step);
            fflush(stdout);
            lossSum = 0;
            rightSum = seen = 0;
        }
        if (step % 2000 == 0 || step == o.steps) {
            // Held-out recordings: one 2 s crop from the middle of each, named by the classifier (margin off).
            float keepMargin = net.margin;
            net.margin = 0;
            int ok = 0, total = 0;
            for (size_t i = 0; i + B <= st.held.size(); i += B) {
                for (int b = 0; b < B; b++) {
                    const Utt& u = st.held[i + b];
                    fill(st, u, (int)(u.frames - T) / 2, T, host.data() + (size_t)b * T * kBands);
                    labels[b] = u.speaker;
                }
                be->upload(x, host.data(), host.size());
                int heldRight = 0;
                net.forward_loss(x, labels.data(), B, T, false, &heldRight);
                ok += heldRight;
                total += B;
            }
            net.margin = keepMargin;
            if (total) printf("  held-out recordings named right: %.1f%% of %d\n", 100.0 * ok / total, total);
            net.save(ckpt.c_str());
        }
    }
    be->free(x);
    if (!net.save(o.out)) { fprintf(stderr, "cannot save the model\n"); return 1; }
    printf("saved %ls\n", o.out);
    return 0;
}
