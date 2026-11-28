// Log mel filterbank. See features.h. Per 25 ms frame: remove the mean, pre-emphasis 0.97, a Povey window (Hann to
// the power 0.85), a 512-point FFT, power spectrum, 80 triangular mel bands from 20 to 7600 Hz, natural log.
#include "features.h"

#include <cmath>
#include <complex>

namespace {

constexpr int kFft = 512;
constexpr int kBins = kFft / 2 + 1;
constexpr double kPi = 3.14159265358979323846;

double mel(double hz) { return 1127.0 * std::log(1.0 + hz / 700.0); }

void fft(std::complex<float>* x) {
    for (int i = 1, j = 0; i < kFft; i++) {
        int bit = kFft >> 1;
        for (; j & bit; bit >>= 1) j ^= bit;
        j ^= bit;
        if (i < j) std::swap(x[i], x[j]);
    }
    for (int len = 2; len <= kFft; len <<= 1) {
        double a = -2 * kPi / len;
        std::complex<float> w((float)std::cos(a), (float)std::sin(a));
        for (int i = 0; i < kFft; i += len) {
            std::complex<float> u(1, 0);
            for (int k = 0; k < len / 2; k++) {
                auto t = u * x[i + k + len / 2];
                x[i + k + len / 2] = x[i + k] - t;
                x[i + k] += t;
                u *= w;
            }
        }
    }
}

}  // namespace

Fbank::Fbank() {
    for (int i = 0; i < kWindow; i++) _window[i] = (float)std::pow(0.5 - 0.5 * std::cos(2 * kPi * i / (kWindow - 1)), 0.85);
    _weights.assign((size_t)kBands * kBins, 0.0f);
    double lo = mel(20), hi = mel(7600), d = (hi - lo) / (kBands + 1);
    for (int b = 0; b < kBands; b++) {
        double left = lo + b * d, mid = left + d, right = mid + d;
        _centre[b] = (float)(700.0 * (std::exp(mid / 1127.0) - 1.0));
        _lo[b] = kBins;
        _hi[b] = 0;
        for (int k = 1; k < kBins; k++) {
            double m = mel((double)k * kRate / kFft), w = 0;
            if (m > left && m < right) w = m <= mid ? (m - left) / d : (right - m) / d;
            if (w > 0) {
                _weights[(size_t)b * kBins + k] = (float)w;
                if (k < _lo[b]) _lo[b] = k;
                if (k + 1 > _hi[b]) _hi[b] = k + 1;
            }
        }
    }
}

int Fbank::compute(const float* s, int n, std::vector<float>* out) const {
    if (n < kWindow) return 0;
    int frames = 1 + (n - kWindow) / kHop;
    out->reserve(out->size() + (size_t)frames * kBands);
    float buf[kWindow];
    std::complex<float> x[kFft];
    float power[kBins];
    for (int f = 0; f < frames; f++) {
        const float* p = s + (size_t)f * kHop;
        double mean = 0;
        for (int i = 0; i < kWindow; i++) mean += p[i];
        mean /= kWindow;
        for (int i = 0; i < kWindow; i++) buf[i] = (float)(p[i] - mean);
        for (int i = kWindow - 1; i > 0; i--) buf[i] -= 0.97f * buf[i - 1];
        buf[0] -= 0.97f * buf[0];
        for (int i = 0; i < kFft; i++) x[i] = i < kWindow ? std::complex<float>(buf[i] * _window[i], 0) : 0;
        fft(x);
        for (int k = 0; k < kBins; k++) power[k] = std::norm(x[k]);
        for (int b = 0; b < kBands; b++) {
            double e = 0;
            const float* w = &_weights[(size_t)b * kBins];
            for (int k = _lo[b]; k < _hi[b]; k++) e += w[k] * power[k];
            out->push_back((float)std::log(e > 1.1920929e-7 ? e : 1.1920929e-7));
        }
    }
    return frames;
}
