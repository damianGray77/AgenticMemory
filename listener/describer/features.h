// Spectrum features for the describer: 80 log mel-band energies every 10 ms over 25 ms windows of 16 kHz audio
// (the usual speaker-recognition front end). Samples are on the 16-bit scale (-32768..32767), whatever the source.
// The same code prepares the training collections and, later, the listener's clips, so the two always match.
#pragma once
#include <cstdint>
#include <vector>

constexpr int kRate = 16000;
constexpr int kBands = 80;
constexpr int kWindow = 400;    // 25 ms
constexpr int kHop = 160;       // 10 ms

// Stored features are one byte per value: v = kLo + q * kStep (natural log of band energy).
constexpr float kLo = -2.0f;
constexpr float kStep = 1.0f / 7.5f;

class Fbank {
public:
    Fbank();
    // Frames: 1 + (n - kWindow) / kHop, or 0 when n < kWindow. Appends kBands floats per frame to *out.
    int compute(const float* samples, int n, std::vector<float>* out) const;
    // Band centre frequency in Hz (for tests).
    float centre(int band) const { return _centre[band]; }

private:
    float _window[kWindow];
    std::vector<float> _weights;    // kBands x 257
    int _lo[kBands], _hi[kBands];
    float _centre[kBands];
};

inline uint8_t quantise(float v) {
    float q = (v - kLo) / kStep + 0.5f;
    return (uint8_t)(q < 0 ? 0 : q > 255 ? 255 : q);
}
inline float dequantise(uint8_t q) { return kLo + q * kStep; }
