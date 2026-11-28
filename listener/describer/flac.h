// A FLAC decoder: whole file in memory to 32-bit samples. Enough of the format for speech collections (any block
// size, fixed and LPC subframes, the stereo modes, up to 32 bits per sample); no seeking, no streaming. Each file
// carries the MD5 of its own decoded audio in STREAMINFO, so flac_check() can prove a decode exact without any other
// decoder to compare against.
#pragma once
#include <cstdint>
#include <string>
#include <vector>

struct FlacAudio {
    uint32_t rate = 0;
    uint32_t channels = 0;
    uint32_t bits = 0;
    uint64_t frames = 0;            // samples per channel
    std::vector<int32_t> samples;   // interleaved, frames * channels
    uint8_t md5[16] = {};           // from STREAMINFO; all zero when the encoder left it out
};

// Decodes a whole FLAC file held in memory. On failure returns false with a reason in *error.
bool flac_decode(const uint8_t* data, size_t size, FlacAudio* out, std::string* error);

// Reads and decodes a file.
bool flac_decode_file(const wchar_t* path, FlacAudio* out, std::string* error);

// True when the MD5 of the decoded samples matches STREAMINFO's (also true, with *checked false, when there is none).
bool flac_check(const FlacAudio& audio, bool* checked);
