// The describer's frame layers on the NPU through DirectML. See npu.h.
#include "npu.h"

#include "features.h"

#include <windows.h>
#include <initguid.h>   // defines the DXCore attribute GUIDs in this file
#include <dxcore.h>
#include <d3d12.h>
#include <DirectML.h>
#include <DirectXPackedVector.h>
#include <immintrin.h>
#include <wrl/client.h>

#include <algorithm>
#include <array>
#include <cmath>
#include <cstring>
#include <vector>

using Microsoft::WRL::ComPtr;
using DirectX::PackedVector::HALF;
using DirectX::PackedVector::XMConvertFloatToHalf;
using DirectX::PackedVector::XMConvertHalfToFloat;

namespace {

constexpr int kLayers = 5;
constexpr int kInputs = 1 + 2 * kLayers;    // the features, then per layer: filter, bias
constexpr UINT64 kAlign = 256;              // weight offsets (DirectML needs 16)
// Chunk sizes in input frames (10 ms each), smallest first: a clip goes through the largest in turns, and what is
// left takes the smallest that holds it. One size is enough: each graph costs the driver's compiler about 40 MB,
// and over 1,191 clips the 214-frame graph alone (2 s of output a turn) ran as fast as {214, 414, 814, 1614}
// and used less CPU (any single size from 114 to 314 did about as well).
constexpr int kChunks[] = {214};

UINT64 tensor_bytes(UINT64 elems) { return (elems * sizeof(HALF) + 3) & ~3ull; }
UINT64 align(UINT64 n) { return (n + kAlign - 1) & ~(kAlign - 1); }

struct Fail {
    std::string why;
};
void check(HRESULT hr, const char* what) {
    if (FAILED(hr)) {
        char b[160];
        snprintf(b, sizeof b, "%s failed (0x%08lX)", what, (unsigned long)hr);
        throw Fail{b};
    }
}

// One buffer tensor description that stays alive while the graph is built.
struct Tensor {
    UINT sizes[4];
    DML_BUFFER_TENSOR_DESC buf;
    DML_TENSOR_DESC desc;
    Tensor(UINT n, UINT c, UINT h, UINT w, bool owned) : sizes{n, c, h, w} {
        buf = {DML_TENSOR_DATA_TYPE_FLOAT16, owned ? DML_TENSOR_FLAG_OWNED_BY_DML : DML_TENSOR_FLAG_NONE, 4, sizes, nullptr,
               tensor_bytes((UINT64)n * c * h * w)};
        desc = {DML_TENSOR_TYPE_BUFFER, &buf};
    }
    Tensor(const Tensor&) = delete;
};

}  // namespace

struct NpuFrames::Impl {
    std::string adapter;
    ComPtr<ID3D12Device> dev;
    ComPtr<ID3D12CommandQueue> queue;
    ComPtr<ID3D12CommandAllocator> alloc;
    ComPtr<ID3D12GraphicsCommandList> list;
    ComPtr<ID3D12Fence> fence;
    UINT64 fenceValue = 0;
    HANDLE event = nullptr;
    ComPtr<IDMLDevice1> dml;
    ComPtr<IDMLCommandRecorder> recorder;
    int pool = 0, receptive = 0;
    Net::FrameLayer last;   // the last frame layer (its batch normalisation runs on the CPU)

    struct Graph {
        int tin = 0, tout = 0;
        ComPtr<IDMLCompiledOperator> op;
        ComPtr<ID3D12DescriptorHeap> heap;
        ComPtr<IDMLBindingTable> table;
        ComPtr<ID3D12Resource> persistent, temporary, x, y, upload, readback;
        // One chunk's work, recorded once and run again for every chunk (recording a dispatch costs this driver
        // milliseconds of CPU): upload -> x, the graph, y -> readback.
        ComPtr<ID3D12CommandAllocator> runAlloc;
        ComPtr<ID3D12GraphicsCommandList> run;
        UINT64 xBytes = 0, yBytes = 0;
        HALF* up = nullptr;
        HALF* down = nullptr;
    };
    std::vector<Graph> graphs;

    ~Impl() {
        for (auto& g : graphs) {
            if (g.up) g.upload->Unmap(0, nullptr);
            if (g.down) g.readback->Unmap(0, nullptr);
        }
        if (event) CloseHandle(event);
    }

    ComPtr<ID3D12Resource> buffer(UINT64 size, D3D12_HEAP_TYPE heap, D3D12_RESOURCE_STATES state) {
        D3D12_HEAP_PROPERTIES hp{};
        hp.Type = heap;
        D3D12_RESOURCE_DESC d{};
        d.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
        d.Width = std::max<UINT64>(size, 4);
        d.Height = 1;
        d.DepthOrArraySize = 1;
        d.MipLevels = 1;
        d.SampleDesc.Count = 1;
        d.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
        d.Flags = heap == D3D12_HEAP_TYPE_DEFAULT ? D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS : D3D12_RESOURCE_FLAG_NONE;
        ComPtr<ID3D12Resource> r;
        check(dev->CreateCommittedResource(&hp, D3D12_HEAP_FLAG_NONE, &d, state, nullptr, IID_PPV_ARGS(&r)), "CreateCommittedResource");
        return r;
    }

    void barrier(ID3D12Resource* r, D3D12_RESOURCE_STATES from, D3D12_RESOURCE_STATES to, ID3D12GraphicsCommandList* on = nullptr) {
        D3D12_RESOURCE_BARRIER b{};
        b.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
        b.Transition.pResource = r;
        b.Transition.Subresource = D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES;
        b.Transition.StateBefore = from;
        b.Transition.StateAfter = to;
        (on ? on : list.Get())->ResourceBarrier(1, &b);
    }

    // Runs a closed command list and waits for it.
    void execute(ID3D12CommandList* l) {
        queue->ExecuteCommandLists(1, &l);
        check(queue->Signal(fence.Get(), ++fenceValue), "Signal");
        if (fence->GetCompletedValue() < fenceValue) {
            check(fence->SetEventOnCompletion(fenceValue, event), "SetEventOnCompletion");
            WaitForSingleObject(event, INFINITE);
        }
        check(dev->GetDeviceRemovedReason(), "the device");
    }

    // Runs what the setup command list holds, waits, and opens it again.
    void submit() {
        check(list->Close(), "Close");
        execute(list.Get());
        check(alloc->Reset(), "Reset allocator");
        check(list->Reset(alloc.Get(), nullptr), "Reset list");
    }

    void open_device() {
        // System32 only, so no copy beside the program can stand in for them; the imports are delay-loaded.
        for (const wchar_t* dll : {L"dxcore.dll", L"d3d12.dll", L"DirectML.dll"})
            if (!LoadLibraryExW(dll, nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32)) throw Fail{"no DirectML on this Windows"};
        ComPtr<IDXCoreAdapterFactory> factory;
        check(DXCoreCreateAdapterFactory(IID_PPV_ARGS(&factory)), "DXCoreCreateAdapterFactory");
        const GUID ml[] = {DXCORE_ADAPTER_ATTRIBUTE_D3D12_GENERIC_ML};
        ComPtr<IDXCoreAdapterList> adapters;
        check(factory->CreateAdapterList(1, ml, IID_PPV_ARGS(&adapters)), "CreateAdapterList");
        // The NPU: a hardware machine-learning adapter that is not a graphics card.
        ComPtr<IDXCoreAdapter> npu;
        for (uint32_t i = 0; i < adapters->GetAdapterCount() && !npu; i++) {
            ComPtr<IDXCoreAdapter> a;
            if (FAILED(adapters->GetAdapter(i, IID_PPV_ARGS(&a)))) continue;
            bool hardware = false;
            a->GetProperty(DXCoreAdapterProperty::IsHardware, &hardware);
            if (hardware && !a->IsAttributeSupported(DXCORE_ADAPTER_ATTRIBUTE_D3D12_GRAPHICS)) npu = a;
        }
        if (!npu) throw Fail{"no NPU"};
        size_t n = 0;
        if (SUCCEEDED(npu->GetPropertySize(DXCoreAdapterProperty::DriverDescription, &n)) && n > 1) {
            adapter.assign(n, '\0');
            npu->GetProperty(DXCoreAdapterProperty::DriverDescription, n, adapter.data());
            adapter.resize(strlen(adapter.c_str()));
        } else {
            adapter = "NPU";
        }
        check(D3D12CreateDevice(npu.Get(), D3D_FEATURE_LEVEL_1_0_GENERIC, IID_PPV_ARGS(&dev)), "D3D12CreateDevice");
        D3D12_COMMAND_QUEUE_DESC qd{};
        qd.Type = D3D12_COMMAND_LIST_TYPE_COMPUTE;
        check(dev->CreateCommandQueue(&qd, IID_PPV_ARGS(&queue)), "CreateCommandQueue");
        check(dev->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_COMPUTE, IID_PPV_ARGS(&alloc)), "CreateCommandAllocator");
        check(dev->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_COMPUTE, alloc.Get(), nullptr, IID_PPV_ARGS(&list)), "CreateCommandList");
        check(dev->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&fence)), "CreateFence");
        event = CreateEventW(nullptr, FALSE, FALSE, nullptr);
        if (!event) throw Fail{"CreateEvent failed"};
        ComPtr<IDMLDevice> d0;
        check(DMLCreateDevice(dev.Get(), DML_CREATE_DEVICE_FLAG_NONE, IID_PPV_ARGS(&d0)), "DMLCreateDevice");
        check(d0.As(&dml), "IDMLDevice1");
        check(dml->CreateCommandRecorder(IID_PPV_ARGS(&recorder)), "CreateCommandRecorder");
    }

    // The frame layers as one graph over tin input frames: five convolutions with ReLU fused, each layer's batch
    // normalisation folded into the next one's weights (build), the last one's left to the CPU (chunk). Input 0 is
    // the features [1, kBands, 1, tin]; the filters and biases are inputs owned by DirectML (the NPU compiles a
    // convolution only with constant weights, and refuses batch normalisation and a ReLU of its own outright).
    void compile(Graph& g, const std::vector<Net::FrameLayer>& layers, int tin) {
        g.tin = tin;
        std::vector<std::unique_ptr<Tensor>> keep;
        auto tensor = [&](UINT c, UINT h, UINT w, UINT n, bool owned) {
            keep.push_back(std::make_unique<Tensor>(n, c, h, w, owned));
            return &keep.back()->desc;
        };
        DML_OPERATOR_DESC relu{DML_OPERATOR_ACTIVATION_RELU, nullptr};
        DML_ACTIVATION_RELU_OPERATOR_DESC reluDesc{nullptr, nullptr};
        relu.Desc = &reluDesc;
        std::vector<DML_CONVOLUTION_OPERATOR_DESC> convs(kLayers);
        std::vector<ComPtr<IDMLOperator>> ops;
        std::vector<DML_OPERATOR_GRAPH_NODE_DESC> nodeDescs(kLayers);
        UINT strides[2] = {1, 1}, pad[2] = {0, 0}, outPad[2] = {0, 0};
        std::vector<std::array<UINT, 2>> dil(kLayers);
        int t = tin;
        const DML_TENSOR_DESC* prev = tensor(kBands, 1, (UINT)tin, 1, false);
        for (int l = 0; l < kLayers; l++) {
            const auto& L = layers[l];
            const int span = L.off.back() - L.off.front();
            const int tout = t - span;
            dil[l] = {1u, 1u};
            auto filt = tensor((UINT)L.in, 1, (UINT)(span + 1), (UINT)L.out, true);
            auto bias = tensor((UINT)L.out, 1, 1, 1, true);
            auto out = tensor((UINT)L.out, 1, (UINT)tout, 1, false);
            convs[l] = {prev, filt, bias, out, DML_CONVOLUTION_MODE_CROSS_CORRELATION, DML_CONVOLUTION_DIRECTION_FORWARD, 2,
                        strides, dil[l].data(), pad, pad, outPad, 1, &relu};
            DML_OPERATOR_DESC cd{DML_OPERATOR_CONVOLUTION, &convs[l]};
            ComPtr<IDMLOperator> c;
            check(dml->CreateOperator(&cd, IID_PPV_ARGS(&c)), "CreateOperator (convolution)");
            ops.push_back(c);
            prev = out;
            t = tout;
        }
        g.tout = t;
        for (int i = 0; i < kLayers; i++) nodeDescs[i] = {ops[i].Get(), nullptr};
        std::vector<DML_GRAPH_NODE_DESC> nodes(kLayers);
        for (int i = 0; i < kLayers; i++) nodes[i] = {DML_GRAPH_NODE_TYPE_OPERATOR, &nodeDescs[i]};
        std::vector<DML_INPUT_GRAPH_EDGE_DESC> inEdges;
        inEdges.push_back({0, 0, 0, nullptr});
        for (UINT l = 0; l < kLayers; l++) {
            inEdges.push_back({1 + 2 * l, l, 1, nullptr});    // filter
            inEdges.push_back({2 + 2 * l, l, 2, nullptr});    // bias
        }
        std::vector<DML_INTERMEDIATE_GRAPH_EDGE_DESC> midEdges;
        for (UINT i = 0; i + 1 < kLayers; i++) midEdges.push_back({i, 0, i + 1, 0, nullptr});
        DML_OUTPUT_GRAPH_EDGE_DESC outEdge{kLayers - 1, 0, 0, nullptr};
        std::vector<DML_GRAPH_EDGE_DESC> ins(inEdges.size()), mids(midEdges.size());
        for (size_t i = 0; i < ins.size(); i++) ins[i] = {DML_GRAPH_EDGE_TYPE_INPUT, &inEdges[i]};
        for (size_t i = 0; i < mids.size(); i++) mids[i] = {DML_GRAPH_EDGE_TYPE_INTERMEDIATE, &midEdges[i]};
        DML_GRAPH_EDGE_DESC outs[1] = {{DML_GRAPH_EDGE_TYPE_OUTPUT, &outEdge}};
        DML_GRAPH_DESC gd{kInputs, 1, (UINT)nodes.size(), nodes.data(), (UINT)ins.size(), ins.data(), 1, outs,
                          (UINT)mids.size(), mids.data()};
        check(dml->CompileGraph(&gd, DML_EXECUTION_FLAG_ALLOW_HALF_PRECISION_COMPUTATION, IID_PPV_ARGS(&g.op)),
              "CompileGraph");
    }

    // Initialises a compiled graph with the weights (wbuf at the given offsets) and makes its working buffers.
    void initialise(Graph& g, ID3D12Resource* wbuf, const std::vector<UINT64>& offs, const std::vector<UINT64>& sizes) {
        IDMLCompiledOperator* ops[] = {g.op.Get()};
        ComPtr<IDMLOperatorInitializer> init;
        check(dml->CreateOperatorInitializer(1, ops, IID_PPV_ARGS(&init)), "CreateOperatorInitializer");
        auto ip = init->GetBindingProperties(), ep = g.op->GetBindingProperties();
        const UINT nd = std::max({ip.RequiredDescriptorCount, ep.RequiredDescriptorCount, 1u});
        const UINT64 temp = std::max(ip.TemporaryResourceSize, ep.TemporaryResourceSize);
        D3D12_DESCRIPTOR_HEAP_DESC hd{D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV, nd, D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE, 0};
        check(dev->CreateDescriptorHeap(&hd, IID_PPV_ARGS(&g.heap)), "CreateDescriptorHeap");
        DML_BINDING_TABLE_DESC bt{init.Get(), g.heap->GetCPUDescriptorHandleForHeapStart(), g.heap->GetGPUDescriptorHandleForHeapStart(), nd};
        check(dml->CreateBindingTable(&bt, IID_PPV_ARGS(&g.table)), "CreateBindingTable");
        if (temp) {
            g.temporary = buffer(temp, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COMMON);
            barrier(g.temporary.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        }
        if (ep.PersistentResourceSize) {
            g.persistent = buffer(ep.PersistentResourceSize, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COMMON);
            barrier(g.persistent.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        }
        DML_BUFFER_BINDING tb{g.temporary.Get(), 0, temp}, pb{g.persistent.Get(), 0, ep.PersistentResourceSize};
        DML_BINDING_DESC td{DML_BINDING_TYPE_BUFFER, &tb}, pd{DML_BINDING_TYPE_BUFFER, &pb};
        std::vector<DML_BUFFER_BINDING> wb(kInputs, DML_BUFFER_BINDING{nullptr, 0, 0});
        for (int i = 1; i < kInputs; i++) wb[i] = {wbuf, offs[i], sizes[i]};
        DML_BUFFER_ARRAY_BINDING wa{kInputs, wb.data()};
        DML_BINDING_DESC wd{DML_BINDING_TYPE_BUFFER_ARRAY, &wa};
        if (ip.TemporaryResourceSize) g.table->BindTemporaryResource(&td);
        g.table->BindInputs(1, &wd);
        if (ep.PersistentResourceSize) g.table->BindOutputs(1, &pd);
        ID3D12DescriptorHeap* heaps[] = {g.heap.Get()};
        list->SetDescriptorHeaps(1, heaps);
        recorder->RecordDispatch(list.Get(), init.Get(), g.table.Get());
        submit();

        g.xBytes = tensor_bytes((UINT64)kBands * g.tin);
        g.yBytes = tensor_bytes((UINT64)pool * g.tout);
        g.x = buffer(g.xBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COMMON);
        g.y = buffer(g.yBytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COMMON);
        g.upload = buffer(g.xBytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
        g.readback = buffer(g.yBytes, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_STATE_COPY_DEST);
        check(g.upload->Map(0, nullptr, (void**)&g.up), "Map upload");
        D3D12_RANGE all{0, (SIZE_T)g.yBytes};
        check(g.readback->Map(0, &all, (void**)&g.down), "Map readback");

        bt.Dispatchable = g.op.Get();
        check(g.table->Reset(&bt), "Reset binding table");
        if (ep.TemporaryResourceSize) g.table->BindTemporaryResource(&td);
        if (ep.PersistentResourceSize) g.table->BindPersistentResource(&pd);
        DML_BUFFER_BINDING xb{g.x.Get(), 0, g.xBytes}, yb{g.y.Get(), 0, g.yBytes};
        std::vector<DML_BINDING_DESC> in(kInputs, DML_BINDING_DESC{DML_BINDING_TYPE_NONE, nullptr});
        in[0] = {DML_BINDING_TYPE_BUFFER, &xb};
        DML_BINDING_DESC out{DML_BINDING_TYPE_BUFFER, &yb};
        g.table->BindInputs(kInputs, in.data());
        g.table->BindOutputs(1, &out);

        check(dev->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_COMPUTE, IID_PPV_ARGS(&g.runAlloc)), "CreateCommandAllocator");
        check(dev->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_COMPUTE, g.runAlloc.Get(), nullptr, IID_PPV_ARGS(&g.run)), "CreateCommandList");
        auto* r = g.run.Get();
        barrier(g.x.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_COPY_DEST, r);
        r->CopyBufferRegion(g.x.Get(), 0, g.upload.Get(), 0, g.xBytes);
        barrier(g.x.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, r);
        barrier(g.y.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_UNORDERED_ACCESS, r);
        r->SetDescriptorHeaps(1, heaps);
        recorder->RecordDispatch(r, g.op.Get(), g.table.Get());
        barrier(g.y.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COPY_SOURCE, r);
        r->CopyBufferRegion(g.readback.Get(), 0, g.y.Get(), 0, g.yBytes);
        barrier(g.y.Get(), D3D12_RESOURCE_STATE_COPY_SOURCE, D3D12_RESOURCE_STATE_COMMON, r);
        barrier(g.x.Get(), D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATE_COMMON, r);
        check(r->Close(), "Close");
    }

    void build(const Net& net) {
        open_device();
        auto layers = net.frame_layers();
        pool = layers.back().out;
        receptive = net.receptive();
        // The weights in DirectML's layout, float16, in one buffer: filter [out, in, 1, k] from W [out, k * in].
        std::vector<HALF> all;
        std::vector<UINT64> offs(kInputs, 0), sizes(kInputs, 0);
        auto put = [&](int input, const std::vector<float>& v) {
            UINT64 at = align((UINT64)all.size() * sizeof(HALF));
            all.resize(at / sizeof(HALF) + (tensor_bytes(v.size()) / sizeof(HALF)), HALF(0));
            for (size_t i = 0; i < v.size(); i++) all[at / sizeof(HALF) + i] = XMConvertFloatToHalf(v[i]);
            offs[input] = at;
            sizes[input] = tensor_bytes(v.size());
        };
        // Batch normalisation is scale[c] * z + shift[c] per channel; the layer after it is linear in its input, so
        // its filter takes the scale and its bias the shift: exact up to rounding. The last layer's stays (chunk).
        std::vector<double> scale, shift;
        // The NPU compiles no dilated convolution, so a spliced layer is a plain one over its whole span with zeros
        // between the taps ({-2, 0, 2} is five wide, the middle and outer taps set).
        for (int l = 0; l < kLayers; l++) {
            const auto& L = layers[l];
            const int k = (int)L.off.size(), width = L.off.back() - L.off.front() + 1;
            std::vector<float> f((size_t)L.out * L.in * width, 0.0f), b(L.out);
            for (int o = 0; o < L.out; o++) {
                double bias = L.b[o];
                for (int j = 0; j < k; j++)
                    for (int c = 0; c < L.in; c++) {
                        double w = L.W[(size_t)o * k * L.in + (size_t)j * L.in + c];
                        if (l > 0) { bias += w * shift[c]; w *= scale[c]; }
                        f[((size_t)o * L.in + c) * width + (L.off[j] - L.off.front())] = (float)w;
                    }
                b[o] = (float)bias;
            }
            put(1 + 2 * l, f);
            put(2 + 2 * l, b);
            scale.assign(L.out, 0);
            shift.assign(L.out, 0);
            for (int c = 0; c < L.out; c++) {
                scale[c] = L.gamma[c] / std::sqrt((double)L.var[c] + 1e-5);
                shift[c] = L.beta[c] - L.mean[c] * scale[c];
            }
        }
        last = layers.back();
        all.resize(align(all.size() * sizeof(HALF)) / sizeof(HALF), HALF(0));
        const UINT64 wbytes = (UINT64)all.size() * sizeof(HALF);
        auto wbuf = buffer(wbytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COMMON);
        auto wup = buffer(wbytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
        void* p = nullptr;
        check(wup->Map(0, nullptr, &p), "Map weights");
        memcpy(p, all.data(), wbytes);
        wup->Unmap(0, nullptr);
        barrier(wbuf.Get(), D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATE_COPY_DEST);
        list->CopyBufferRegion(wbuf.Get(), 0, wup.Get(), 0, wbytes);
        barrier(wbuf.Get(), D3D12_RESOURCE_STATE_COPY_DEST, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        submit();
        graphs.resize(sizeof(kChunks) / sizeof(kChunks[0]));
        for (size_t i = 0; i < graphs.size(); i++) {
            compile(graphs[i], layers, kChunks[i]);
            initialise(graphs[i], wbuf.Get(), offs, sizes);
        }
    }

    std::vector<float> stage;
    std::vector<HALF> halves;

    // One chunk: input frames [from, from + g.tin) of x (zeros past T), output frames [from, from + n) into y5.
    void chunk(Graph& g, const float* x, int T, int from, int n, float* y5) {
        // Channel-major floats in ordinary memory, then float16 eight at a time (F16C), then one copy into the upload
        // heap (write-combined: written once, in order).
        const int have = std::min(g.tin, T - from);
        stage.assign((size_t)kBands * g.tin, 0.0f);
        for (int t = 0; t < have; t++) {
            const float* row = x + (size_t)(from + t) * kBands;
            for (int c = 0; c < kBands; c++) stage[(size_t)c * g.tin + t] = row[c];
        }
        halves.resize(stage.size());
        size_t i = 0;
        for (; i + 8 <= stage.size(); i += 8)
            _mm_storeu_si128((__m128i*)(halves.data() + i), _mm256_cvtps_ph(_mm256_loadu_ps(stage.data() + i), _MM_FROUND_TO_NEAREST_INT));
        for (; i < stage.size(); i++) halves[i] = XMConvertFloatToHalf(stage[i]);
        memcpy(g.up, halves.data(), halves.size() * sizeof(HALF));
        execute(g.run.Get());
        // The last layer's batch normalisation, written as the CPU backend's bn_infer writes it.
        for (int c = 0; c < pool; c++) {
            const float gamma = last.gamma[c], mean = last.mean[c], sd = std::sqrt(last.var[c] + 1e-5f), beta = last.beta[c];
            for (int t = 0; t < n; t++)
                y5[(size_t)(from + t) * pool + c] = gamma * (XMConvertHalfToFloat(g.down[(size_t)c * g.tout + t]) - mean) / sd + beta;
        }
    }
};

NpuFrames::NpuFrames(Impl* impl) : _impl(impl) {}
NpuFrames::~NpuFrames() { delete _impl; }
const std::string& NpuFrames::adapter() const { return _impl->adapter; }

std::unique_ptr<NpuFrames> NpuFrames::open(const Net& net, std::string* why) {
    auto* impl = new Impl;
    try {
        impl->build(net);
        return std::unique_ptr<NpuFrames>(new NpuFrames(impl));
    } catch (const Fail& f) {
        if (why) *why = f.why;
    } catch (const std::exception& e) {
        if (why) *why = e.what();
    }
    delete impl;
    return nullptr;
}

bool NpuFrames::run(const float* x, int T, float* y5) {
    Impl& m = *_impl;
    const int tout = T - m.receptive;
    if (tout <= 0) return false;
    try {
        for (int from = 0; from < tout;) {
            const int left = tout - from;
            Impl::Graph* g = &m.graphs.back();
            if (left < g->tout)
                for (auto& c : m.graphs)
                    if (c.tout >= left) { g = &c; break; }
            const int n = std::min(left, g->tout);
            m.chunk(*g, x, T, from, n, y5);
            from += n;
        }
        return true;
    } catch (const Fail&) {
        return false;
    }
}

bool embed_clip(Net* net, NpuFrames* npu, std::vector<float>& feats, int T, float* print) {
    if (npu) {
        // Mean normalisation as the backends do it (a double sum, a float mean), then the frame layers on the NPU.
        for (int c = 0; c < kBands; c++) {
            double s = 0;
            for (int t = 0; t < T; t++) s += feats[(size_t)t * kBands + c];
            const float mean = (float)(s / T);
            for (int t = 0; t < T; t++) feats[(size_t)t * kBands + c] -= mean;
        }
        const int tout = T - net->receptive();
        std::vector<float> y5((size_t)tout * net->config().pool);
        if (npu->run(feats.data(), T, y5.data())) { net->embed_tail(y5.data(), tout, print); return true; }
        // The device failed: this clip goes to the CPU (normalising features already normalised changes nothing).
    }
    Backend* be = net->backend();
    float* x = be->alloc(feats.size());
    be->upload(x, feats.data(), feats.size());
    net->embed(x, 1, T, print);
    be->free(x);
    return false;
}
