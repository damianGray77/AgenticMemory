// The describer network. See net.h.
#include "net.h"
#include "features.h"

#include <algorithm>
#include <cmath>
#include <cstring>

namespace {
constexpr uint32_t kMagic = 0x31534544;   // "DES1"
}

Param* Net::add(size_t n, bool decay) {
    Param q;
    q.n = n;
    q.decay = decay;
    q.p = _be->alloc(n);
    if (!_infer) {
        q.g = _be->alloc(n);
        q.m = _be->alloc(n);
        q.v = _be->alloc(n);
    }
    _params.push_back(q);
    return nullptr;     // pointers are taken after all params exist (the vector may move)
}

Net::Net(Backend* be, const NetConfig& cfg, uint32_t seed, bool inference) : _be(be), _cfg(cfg), _infer(inference) {
    const std::vector<std::vector<int>> offs = {{-2, -1, 0, 1, 2}, {-2, 0, 2}, {-3, 0, 3}, {0}, {0}};
    const int outs[5] = {cfg.channels, cfg.channels, cfg.channels, cfg.channels, cfg.pool};
    int in = kBands;
    for (int l = 0; l < 6; l++) {
        Layer L;
        L.off = l < 5 ? offs[l] : std::vector<int>{0};
        L.in = l < 5 ? in : 2 * cfg.pool;
        L.out = l < 5 ? outs[l] : cfg.embed;
        _layers.push_back(L);
        in = L.out;
    }
    _params.reserve(4 * 6 + 1);
    for (auto& L : _layers) {
        add((size_t)L.out * L.in * L.off.size(), true);
        add(L.out, false);
        add(L.out, false);
        add(L.out, false);
    }
    if (!_infer) add((size_t)cfg.classes * cfg.embed, true);
    std::mt19937 rng(seed);
    for (size_t l = 0; l < _layers.size(); l++) {
        auto& L = _layers[l];
        L.W = &_params[4 * l];
        L.b = &_params[4 * l + 1];
        L.gamma = &_params[4 * l + 2];
        L.beta = &_params[4 * l + 3];
        L.rmean = _be->alloc(L.out);
        L.rvar = _be->alloc(L.out);
        if (_infer) continue;     // load fills every parameter
        size_t fan = (size_t)L.in * L.off.size();
        std::uniform_real_distribution<float> u(-std::sqrt(6.0f / fan), std::sqrt(6.0f / fan));
        std::vector<float> h(L.W->n);
        for (auto& v : h) v = u(rng);
        _be->upload(L.W->p, h.data(), h.size());
        std::vector<float> one(L.out, 1.0f);
        _be->upload(L.gamma->p, one.data(), one.size());
        _be->upload(L.rvar, one.data(), one.size());
    }
    if (_infer) return;
    _cls = &_params.back();
    std::normal_distribution<float> nd(0, 1);
    std::vector<float> h(_cls->n);
    for (auto& v : h) v = nd(rng);
    _be->upload(_cls->p, h.data(), h.size());
}

Net::~Net() {
    ensure(0, 0);
    for (auto& q : _params)
        for (float* p : {q.p, q.g, q.m, q.v})
            if (p) _be->free(p);
    for (auto& L : _layers) { _be->free(L.rmean); _be->free(L.rvar); }
}

void Net::ensure(int B, int T) {
    if (B == _B && T == _T) return;
    for (float* p : _scratch) _be->free(p);
    _scratch.clear();
    for (auto& L : _layers) L.xs = L.z = L.xhat = L.istd = L.y = nullptr;
    _pooled = _dpool = _demb = _x = nullptr;
    _dbuf[0] = _dbuf[1] = nullptr;
    delete[] _labels;
    _labels = nullptr;
    _B = B;
    _T = T;
    if (B == 0) return;
    auto take = [&](size_t n) { float* p = _be->alloc(n); _scratch.push_back(p); return p; };
    int t = T;
    if (_infer) {
        // Layer l reads layer l - 1's output and writes act[l % 2], z and y in one (the normalisation is
        // elementwise); the spliced inputs share one buffer.
        size_t act = 0, xs = 1;
        for (size_t l = 0; l < _layers.size(); l++) {
            auto& L = _layers[l];
            L.tin = l < 5 ? t : 1;
            L.tout = l < 5 ? t - (L.off.back() - L.off.front()) : 1;
            size_t rows = (size_t)B * L.tout;
            act = std::max(act, rows * L.out);
            if (L.off.size() > 1) xs = std::max(xs, rows * L.in * L.off.size());
            if (l < 5) t = L.tout;
        }
        float* a[2] = {take(act), take(act)};
        float* s = take(xs);
        for (size_t l = 0; l < _layers.size(); l++) {
            _layers[l].z = _layers[l].y = a[l % 2];
            if (_layers[l].off.size() > 1) _layers[l].xs = s;
        }
        _pooled = take((size_t)B * 2 * _cfg.pool);
        return;
    }
    size_t big = (size_t)B * T * kBands, bigXs = 0;
    for (size_t l = 0; l < _layers.size(); l++) {
        auto& L = _layers[l];
        int k = (int)L.off.size();
        L.tin = l < 5 ? t : 1;
        L.tout = l < 5 ? t - (L.off.back() - L.off.front()) : 1;
        size_t rows = (size_t)B * L.tout;
        if (k > 1) { L.xs = take(rows * L.in * k); bigXs = std::max(bigXs, rows * L.in * k); }
        L.z = take(rows * L.out);
        L.xhat = take(rows * L.out);
        L.istd = take(L.out);
        L.y = take(rows * L.out);
        big = std::max(big, std::max(rows * L.out, (size_t)B * L.tin * L.in));
        if (l < 5) t = L.tout;
    }
    _pooled = take((size_t)B * 2 * _cfg.pool);
    _dpool = take((size_t)B * 2 * _cfg.pool);
    _demb = take((size_t)B * _cfg.embed);
    _dbuf[0] = take(big);
    _dbuf[1] = take(big);
    take(std::max<size_t>(bigXs, 1));   // dxs: always the last scratch buffer
    _labels = new int[B];
}

void Net::layer_forward(Layer& L, const float* x, int B, bool train) {
    int k = (int)L.off.size();
    size_t rows = (size_t)B * L.tout;
    const float* xs = x;
    if (k > 1) { _be->splice(x, L.xs, B, L.tin, L.in, L.off.data(), k); xs = L.xs; }
    _be->gemm(false, true, (int)rows, L.out, L.in * k, 1.0f, xs, L.W->p, 0.0f, L.z);
    _be->add_bias(L.z, L.b->p, (int)rows, L.out);
    bool last = &L == &_layers.back();
    if (!last) _be->relu(L.z, rows * L.out);
    if (train) _be->bn_train(L.z, L.y, L.xhat, L.istd, L.gamma->p, L.beta->p, L.rmean, L.rvar, (int)rows, L.out, 0.99f);
    else _be->bn_infer(L.z, L.y, L.gamma->p, L.beta->p, L.rmean, L.rvar, (int)rows, L.out);
}

void Net::layer_backward(Layer& L, const float* x, float* dy, float* dx, int B) {
    // dz is written over xhat: bn_back reads each xhat before writing that element, and xhat is not needed again.
    int k = (int)L.off.size();
    size_t rows = (size_t)B * L.tout;
    float* dz = L.xhat;
    _be->bn_back(dy, L.xhat, L.istd, L.gamma->p, dz, L.gamma->g, L.beta->g, (int)rows, L.out);
    if (&L != &_layers.back()) _be->relu_back(L.z, dz, rows * L.out);
    _be->bias_grad(dz, L.b->g, (int)rows, L.out);
    const float* xs = k > 1 ? L.xs : x;
    _be->gemm(true, false, L.out, L.in * k, (int)rows, 1.0f, dz, xs, 1.0f, L.W->g);
    if (!dx) return;
    if (k > 1) {
        float* dxs = _scratch.back();
        _be->gemm(false, false, (int)rows, L.in * k, L.out, 1.0f, dz, L.W->p, 0.0f, dxs);
        _be->zero(dx, (size_t)B * L.tin * L.in);
        _be->splice_back(dxs, dx, B, L.tin, L.in, L.off.data(), k);
    } else {
        _be->gemm(false, false, (int)rows, L.in, L.out, 1.0f, dz, L.W->p, 0.0f, dx);
    }
}

double Net::forward_loss(float* x, const int* labels, int B, int T, bool train, int* right) {
    ensure(B, T);
    _x = x;
    _be->mean_norm(x, B, T, kBands);
    const float* in = x;
    for (int l = 0; l < 5; l++) { layer_forward(_layers[l], in, B, train); in = _layers[l].y; }
    auto& L5 = _layers[4];
    _be->stats_pool(L5.y, _pooled, B, L5.tout, _cfg.pool);
    layer_forward(_layers[5], _pooled, B, train);
    memcpy(_labels, labels, B * sizeof(int));
    return _be->am_softmax(_layers[5].y, _cls->p, _labels, B, _cfg.embed, _cfg.classes, scale, margin, _demb, _cls->g, right);
}

void Net::backward() {
    // The loss already wrote d(embedding) into _demb and added to the classifier's gradient.
    int B = _B;
    layer_backward(_layers[5], _pooled, _demb, _dpool, B);
    float* d = _dbuf[0];
    _be->stats_pool_back(_layers[4].y, _pooled, _dpool, d, B, _layers[4].tout, _cfg.pool);
    for (int l = 4; l >= 0; l--) {
        float* dx = l > 0 ? (d == _dbuf[0] ? _dbuf[1] : _dbuf[0]) : nullptr;
        layer_backward(_layers[l], l > 0 ? _layers[l - 1].y : _x, d, dx, B);
        d = dx;
    }
}

void Net::zero_grads() {
    for (auto& q : _params) _be->zero(q.g, q.n);
}

void Net::step(float lr, float wd, int t) {
    for (auto& q : _params) _be->adam(q.p, q.g, q.m, q.v, q.n, lr, 0.9f, 0.999f, 1e-8f, q.decay ? wd : 0.0f, t);
}

void Net::embed(float* x, int B, int T, float* out) {
    ensure(B, T);
    _be->mean_norm(x, B, T, kBands);
    const float* in = x;
    for (int l = 0; l < 5; l++) { layer_forward(_layers[l], in, B, false); in = _layers[l].y; }
    _be->stats_pool(_layers[4].y, _pooled, B, _layers[4].tout, _cfg.pool);
    layer_forward(_layers[5], _pooled, B, false);
    _be->download(out, _layers[5].y, (size_t)B * _cfg.embed);
    if (_infer) ensure(0, 0);     // clips differ in length, so nothing would be reused
}

std::vector<Net::FrameLayer> Net::frame_layers() const {
    std::vector<FrameLayer> out;
    auto get = [&](std::vector<float>& v, const float* p, size_t n) { v.resize(n); _be->download(v.data(), p, n); };
    for (int l = 0; l < 5; l++) {
        const Layer& L = _layers[l];
        FrameLayer F;
        F.off = L.off;
        F.in = L.in;
        F.out = L.out;
        get(F.W, L.W->p, L.W->n);
        get(F.b, L.b->p, L.out);
        get(F.mean, L.rmean, L.out);
        get(F.var, L.rvar, L.out);
        get(F.gamma, L.gamma->p, L.out);
        get(F.beta, L.beta->p, L.out);
        out.push_back(std::move(F));
    }
    return out;
}

void Net::embed_tail(const float* y5, int tout, float* out) {
    ensure(1, tout + receptive());
    _be->upload(_layers[4].y, y5, (size_t)tout * _cfg.pool);
    _be->stats_pool(_layers[4].y, _pooled, 1, tout, _cfg.pool);
    layer_forward(_layers[5], _pooled, 1, false);
    _be->download(out, _layers[5].y, _cfg.embed);
    if (_infer) ensure(0, 0);
}

bool Net::save(const wchar_t* path) const {
    FILE* f = _wfopen(path, L"wb");
    if (!f) return false;
    uint32_t head[6] = {kMagic, (uint32_t)_cfg.channels, (uint32_t)_cfg.pool, (uint32_t)_cfg.embed, (uint32_t)_cfg.classes, 0};
    fwrite(head, sizeof head, 1, f);
    std::vector<float> h;
    auto put = [&](const float* p, size_t n) { h.resize(n); _be->download(h.data(), p, n); fwrite(h.data(), sizeof(float), n, f); };
    for (auto& q : _params) put(q.p, q.n);
    for (auto& L : _layers) { put(L.rmean, L.out); put(L.rvar, L.out); }
    bool ok = ferror(f) == 0;
    fclose(f);
    return ok;
}

Net* Net::load(Backend* be, const wchar_t* path, std::string* error, bool inference) {
    FILE* f = _wfopen(path, L"rb");
    if (!f) { *error = "cannot open the model"; return nullptr; }
    uint32_t head[6];
    if (fread(head, sizeof head, 1, f) != 1 || head[0] != kMagic) { fclose(f); *error = "not a describer model"; return nullptr; }
    NetConfig cfg;
    cfg.channels = (int)head[1];
    cfg.pool = (int)head[2];
    cfg.embed = (int)head[3];
    cfg.classes = (int)head[4];
    Net* n = new Net(be, cfg, 0, inference);
    std::vector<float> h;
    bool ok = true;
    auto get = [&](float* p, size_t c) { h.resize(c); ok = ok && fread(h.data(), sizeof(float), c, f) == c; be->upload(p, h.data(), c); };
    for (auto& q : n->_params) get(q.p, q.n);
    if (inference)      // the classifier, last of the parameters
        ok = ok && _fseeki64(f, (long long)cfg.classes * cfg.embed * sizeof(float), SEEK_CUR) == 0;
    for (auto& L : n->_layers) { get(L.rmean, L.out); get(L.rvar, L.out); }
    fclose(f);
    if (!ok) { delete n; *error = "the model file is short"; return nullptr; }
    return n;
}
