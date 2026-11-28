// FLAC decoding, following the format specification (RFC 9639). See flac.h.
#include "flac.h"

#include <windows.h>
#include <bcrypt.h>
#include <cstdio>
#include <cstring>

#pragma comment(lib, "bcrypt.lib")

namespace {

struct Bits {
    const uint8_t* p;
    size_t size;
    size_t pos = 0;     // in bits
    bool bad = false;

    uint32_t get(unsigned n) {     // n <= 32
        if (n == 0) return 0;
        if (pos + n > size * 8) { bad = true; pos = size * 8; return 0; }
        uint64_t v = 0;
        size_t byte = pos >> 3;
        unsigned off = pos & 7;
        // Up to 5 bytes cover any 32-bit field at any bit offset.
        for (unsigned i = 0; i < 5 && byte + i < size; i++) v |= (uint64_t)p[byte + i] << (32 - 8 * i);
        pos += n;
        return (uint32_t)((v << off) >> (40 - n)) & (n == 32 ? 0xFFFFFFFFu : ((1u << n) - 1));
    }
    int32_t sget(unsigned n) {
        if (n == 0) return 0;
        uint32_t v = get(n);
        if (n < 32 && (v >> (n - 1))) v |= ~0u << n;
        return (int32_t)v;
    }
    uint32_t unary() {             // zeros ended by a one; returns the zero count
        uint32_t n = 0;
        for (;;) {
            if (pos >= size * 8) { bad = true; return n; }
            size_t byte = pos >> 3;
            unsigned off = pos & 7;
            uint8_t b = (uint8_t)(p[byte] << off);
            if (b == 0) { n += 8 - off; pos += 8 - off; continue; }
            unsigned lead = 0;
            while (!(b & 0x80)) { b <<= 1; lead++; }
            n += lead;
            pos += lead + 1;
            return n;
        }
    }
    void align() { pos = (pos + 7) & ~(size_t)7; }
};

bool fail(std::string* error, const char* what) {
    if (error) *error = what;
    return false;
}

bool residual(Bits& b, uint32_t block, unsigned order, int64_t* out) {
    unsigned method = b.get(2);
    if (method > 1) return false;
    unsigned paramBits = method == 0 ? 4 : 5, escape = method == 0 ? 15 : 31;
    unsigned partOrder = b.get(4);
    uint32_t parts = 1u << partOrder;
    if ((block >> partOrder) << partOrder != block) return false;
    uint32_t per = block >> partOrder;
    if (per < order) return false;
    uint32_t i = order;
    for (uint32_t part = 0; part < parts; part++) {
        uint32_t n = part == 0 ? per - order : per;
        unsigned k = b.get(paramBits);
        if (k == escape) {
            unsigned raw = b.get(5);
            for (uint32_t j = 0; j < n; j++) out[i++] = b.sget(raw);
        } else {
            for (uint32_t j = 0; j < n; j++) {
                uint64_t q = b.unary();
                uint64_t u = (q << k) | b.get(k);
                out[i++] = (int64_t)(u >> 1) ^ -(int64_t)(u & 1);
            }
        }
        if (b.bad) return false;
    }
    return true;
}

bool subframe(Bits& b, uint32_t block, unsigned bps, int64_t* s) {
    if (b.get(1) != 0) return false;
    unsigned type = b.get(6);
    unsigned wasted = 0;
    if (b.get(1)) wasted = b.unary() + 1;
    if (wasted >= bps) return false;
    bps -= wasted;
    if (type == 0) {
        int64_t v = b.sget(bps);
        for (uint32_t i = 0; i < block; i++) s[i] = v;
    } else if (type == 1) {
        for (uint32_t i = 0; i < block; i++) s[i] = b.sget(bps);
    } else if (type >= 8 && type <= 12) {
        unsigned order = type - 8;
        if (order > block) return false;
        for (unsigned i = 0; i < order; i++) s[i] = b.sget(bps);
        if (!residual(b, block, order, s)) return false;
        for (uint32_t i = order; i < block; i++) {
            switch (order) {
                case 1: s[i] += s[i - 1]; break;
                case 2: s[i] += 2 * s[i - 1] - s[i - 2]; break;
                case 3: s[i] += 3 * s[i - 1] - 3 * s[i - 2] + s[i - 3]; break;
                case 4: s[i] += 4 * s[i - 1] - 6 * s[i - 2] + 4 * s[i - 3] - s[i - 4]; break;
                default: break;
            }
        }
    } else if (type >= 32) {
        unsigned order = type - 31;
        if (order > block) return false;
        for (unsigned i = 0; i < order; i++) s[i] = b.sget(bps);
        unsigned precision = b.get(4) + 1;
        if (precision == 16) return false;
        int shift = b.sget(5);
        if (shift < 0) return false;
        int32_t coef[32];
        for (unsigned i = 0; i < order; i++) coef[i] = b.sget(precision);
        if (!residual(b, block, order, s)) return false;
        for (uint32_t i = order; i < block; i++) {
            int64_t sum = 0;
            for (unsigned j = 0; j < order; j++) sum += (int64_t)coef[j] * s[i - 1 - j];
            s[i] += sum >> shift;
        }
    } else {
        return false;
    }
    if (wasted) for (uint32_t i = 0; i < block; i++) s[i] <<= wasted;
    return !b.bad;
}

}  // namespace

bool flac_decode(const uint8_t* data, size_t size, FlacAudio* out, std::string* error) {
    *out = FlacAudio{};
    if (size < 42 || memcmp(data, "fLaC", 4) != 0) return fail(error, "not a FLAC file");
    size_t at = 4;
    bool haveInfo = false;
    uint32_t maxBlock = 0;
    for (bool last = false; !last;) {
        if (at + 4 > size) return fail(error, "metadata runs past the end");
        last = (data[at] & 0x80) != 0;
        unsigned type = data[at] & 0x7F;
        size_t len = ((size_t)data[at + 1] << 16) | ((size_t)data[at + 2] << 8) | data[at + 3];
        at += 4;
        if (at + len > size) return fail(error, "metadata block runs past the end");
        if (type == 0) {
            if (len < 34) return fail(error, "short STREAMINFO");
            Bits b{data + at, len};
            b.get(16);
            maxBlock = b.get(16);
            b.get(24); b.get(24);
            out->rate = b.get(20);
            out->channels = b.get(3) + 1;
            out->bits = b.get(5) + 1;
            out->frames = ((uint64_t)b.get(4) << 32) | b.get(32);
            memcpy(out->md5, data + at + 18, 16);
            haveInfo = true;
        }
        at += len;
    }
    if (!haveInfo) return fail(error, "no STREAMINFO");
    if (out->channels > 8 || maxBlock == 0) return fail(error, "unsupported STREAMINFO");
    if (out->frames) out->samples.reserve((size_t)out->frames * out->channels);
    std::vector<int64_t> chan[8];
    for (auto& c : chan) c.resize(65536);

    Bits b{data, size, at * 8};
    while (b.pos + 16 <= size * 8) {
        b.align();
        if (b.pos + 16 > size * 8) break;
        size_t frameStart = b.pos;
        uint32_t sync = b.get(15);
        if (sync != 0x7FFC) return fail(error, "lost frame sync");
        b.get(1);                                   // blocking strategy
        unsigned bsCode = b.get(4), srCode = b.get(4), chanCode = b.get(4), ssCode = b.get(3);
        b.get(1);
        // The frame or sample number, UTF-8 style.
        uint32_t first = b.get(8);
        int extra = 0;
        if (first >= 0xC0) { uint32_t m = 0x40; while (first & m) { extra++; m >>= 1; } }
        for (int i = 0; i < extra; i++) b.get(8);
        uint32_t block;
        if (bsCode == 1) block = 192;
        else if (bsCode >= 2 && bsCode <= 5) block = 576u << (bsCode - 2);
        else if (bsCode == 6) block = b.get(8) + 1;
        else if (bsCode == 7) block = b.get(16) + 1;
        else if (bsCode >= 8) block = 256u << (bsCode - 8);
        else return fail(error, "reserved block size");
        if (srCode == 12) b.get(8); else if (srCode == 13 || srCode == 14) b.get(16);
        b.get(8);                                   // header CRC-8 (MD5 checks the audio)
        static const unsigned sizes[8] = {0, 8, 12, 0, 16, 20, 24, 32};
        unsigned bps = ssCode == 0 ? out->bits : sizes[ssCode];
        if (bps == 0) return fail(error, "reserved sample size");
        unsigned nch = chanCode < 8 ? chanCode + 1 : 2;
        if (chanCode > 10 || nch != out->channels) return fail(error, "unexpected channel layout");
        if (block > chan[0].size()) for (auto& c : chan) c.resize(block);
        for (unsigned c = 0; c < nch; c++) {
            unsigned cb = bps + ((chanCode == 8 && c == 1) || (chanCode == 9 && c == 0) || (chanCode == 10 && c == 1) ? 1 : 0);
            if (!subframe(b, block, cb, chan[c].data())) return fail(error, "bad subframe");
        }
        int64_t* l = chan[0].data();
        int64_t* r = chan[1].data();
        if (chanCode == 8) for (uint32_t i = 0; i < block; i++) r[i] = l[i] - r[i];
        else if (chanCode == 9) for (uint32_t i = 0; i < block; i++) l[i] += r[i];
        else if (chanCode == 10)
            for (uint32_t i = 0; i < block; i++) {
                int64_t mid = (l[i] << 1) | (r[i] & 1), side = r[i];
                l[i] = (mid + side) >> 1;
                r[i] = (mid - side) >> 1;
            }
        b.align();
        b.get(16);                                  // frame CRC-16
        if (b.bad) return fail(error, "frame runs past the end");
        for (uint32_t i = 0; i < block; i++)
            for (unsigned c = 0; c < nch; c++) out->samples.push_back((int32_t)chan[c][i]);
        (void)frameStart;
    }
    uint64_t got = out->samples.size() / out->channels;
    if (out->frames && got != out->frames) return fail(error, "sample count differs from STREAMINFO");
    out->frames = got;
    return true;
}

bool flac_decode_file(const wchar_t* path, FlacAudio* out, std::string* error) {
    FILE* f = _wfopen(path, L"rb");
    if (!f) return fail(error, "cannot open file");
    std::vector<uint8_t> buf;
    _fseeki64(f, 0, SEEK_END);
    long long n = _ftelli64(f);
    _fseeki64(f, 0, SEEK_SET);
    if (n > 0) {
        buf.resize((size_t)n);
        if (fread(buf.data(), 1, buf.size(), f) != buf.size()) { fclose(f); return fail(error, "read failed"); }
    }
    fclose(f);
    return flac_decode(buf.data(), buf.size(), out, error);
}

bool flac_check(const FlacAudio& a, bool* checked) {
    static const uint8_t zero[16] = {};
    if (memcmp(a.md5, zero, 16) == 0) { if (checked) *checked = false; return true; }
    if (checked) *checked = true;
    unsigned bytes = (a.bits + 7) / 8;
    std::vector<uint8_t> raw(a.samples.size() * bytes);
    for (size_t i = 0; i < a.samples.size(); i++)
        for (unsigned k = 0; k < bytes; k++) raw[i * bytes + k] = (uint8_t)((uint32_t)a.samples[i] >> (8 * k));
    uint8_t hash[16] = {};
    BCRYPT_ALG_HANDLE alg = nullptr;
    BCRYPT_HASH_HANDLE h = nullptr;
    bool ok = BCryptOpenAlgorithmProvider(&alg, BCRYPT_MD5_ALGORITHM, nullptr, 0) == 0 &&
              BCryptCreateHash(alg, &h, nullptr, 0, nullptr, 0, 0) == 0 &&
              BCryptHashData(h, raw.data(), (ULONG)raw.size(), 0) == 0 &&
              BCryptFinishHash(h, hash, 16, 0) == 0;
    if (h) BCryptDestroyHash(h);
    if (alg) BCryptCloseAlgorithmProvider(alg, 0);
    return ok && memcmp(hash, a.md5, 16) == 0;
}
