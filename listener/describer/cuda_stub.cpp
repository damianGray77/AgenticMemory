// Used when describer.exe is built without the CUDA backend (build.ps1 -NoCuda).
#include "backend.h"
#ifndef DESCRIBER_CUDA
Backend* cuda_backend() { return nullptr; }
#endif
