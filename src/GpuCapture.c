#define COBJMACROS
#include <windows.h>
#include <roapi.h>
#include <winstring.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <d3dcompiler.h>
#include <dwmapi.h>
#include <stdint.h>
#include <stdlib.h>

// WinRT ABI declarations for the capture interfaces missing from the toolchain headers.
typedef struct { int w, h; } Size;
typedef struct { IInspectableVtbl base; HRESULT (WINAPI *sizeName)(void *, HSTRING *);
    HRESULT (WINAPI *size)(void *, Size *); } CaptureItem;
typedef struct { IUnknownVtbl base; HRESULT (WINAPI *window)(void *, HWND, REFIID, void **); } ItemInterop;
typedef struct { IInspectableVtbl base;
    HRESULT (WINAPI *create)(void *, void *, int, int, Size, void **); } PoolFactory;
typedef struct { IInspectableVtbl base;
    HRESULT (WINAPI *recreate)(void *, void *, int, int, Size);
    HRESULT (WINAPI *next)(void *, void **);
    void *addHandler, *removeHandler;
    HRESULT (WINAPI *session)(void *, void *, void **); } FramePool;
typedef struct { IInspectableVtbl base; HRESULT (WINAPI *start)(void *); } Session;
typedef struct { IInspectableVtbl base; void *getCursor; HRESULT (WINAPI *cursor)(void *, boolean); } SessionCursor;
typedef struct { IInspectableVtbl base; HRESULT (WINAPI *surface)(void *, void **);
    HRESULT (WINAPI *time)(void *, INT64 *); HRESULT (WINAPI *size)(void *, Size *); } Frame;
typedef struct { IUnknownVtbl base; HRESULT (WINAPI *texture)(void *, REFIID, void **); } DxgiAccess;
typedef struct { IInspectableVtbl base; HRESULT (WINAPI *close)(void *); } Closable;

static const GUID itemInterop = {0x3628e81b,0x3cac,0x4c60,{0xb7,0xf4,0x23,0xce,0x0e,0x0c,0x33,0x56}};
static const GUID itemId = {0x79c3f95b,0x31f7,0x4ec2,{0xa4,0x64,0x63,0x2e,0xf5,0xd3,0x07,0x60}};
static const GUID poolId = {0x589b103f,0x6bbc,0x5df5,{0xa9,0x91,0x02,0xe2,0x8b,0x3b,0x66,0xd5}};
static const GUID cursorId = {0x2c39ae40,0x7d2e,0x5044,{0x80,0x4e,0x8b,0x67,0x99,0xd4,0xcf,0x9e}};
static const GUID dxgiAccess = {0xa9b3d012,0x3df2,0x4ee3,{0xb8,0xd1,0x86,0x95,0xf4,0x57,0xd3,0xc1}};
static const GUID closable = {0x30d5a829,0x7fa4,0x4026,{0x83,0xbb,0xd7,0x5b,0xae,0x4e,0xa9,0x9e}};

HRESULT WINAPI CreateDirect3D11DeviceFromDXGIDevice(IDXGIDevice *, IInspectable **);
static __typeof__(&RoInitialize) initializeRuntime;
static __typeof__(&RoUninitialize) closeRuntime;
static __typeof__(&RoGetActivationFactory) getFactory;
static __typeof__(&WindowsCreateString) createString;
static __typeof__(&WindowsDeleteString) deleteString;
#define VT(type, object) (*(type **)(object))
#define DROP(value) do { if (value) { IUnknown_Release((IUnknown *)(value)); (value) = NULL; } } while (0)
#define CHECK(call) do { if (FAILED((hr = (call)))) goto done; } while (0)
#define EXPORT __declspec(dllexport)
#define FORMAT DXGI_FORMAT_B8G8R8A8_UNORM

typedef struct {
    ID3D11Texture2D *texture;
    ID3D11ShaderResourceView *source;
    ID3D11RenderTargetView *target;
    int w, h;
} Image;

typedef struct {
    HWND game, window;
    BOOL initialized;
    IInspectable *runtimeDevice;
    IUnknown *pool, *session;
    Size poolSize;
    ID3D11Device *device;
    ID3D11DeviceContext *context;
    IDXGISwapChain1 *swap;
    ID3D11RenderTargetView *screen;
    int windowW, windowH;
    ID3D11VertexShader *vertex;
    ID3D11PixelShader *pixel;
    ID3D11SamplerState *sampler;
    ID3D11BlendState *blend;
    Image video, overlay, snapshot, scan, staging;
    INT64 videoTime, snapshotTime;
    int reading;
} Capture;

static void release_image(Image *image)
{
    DROP(image->target);
    DROP(image->source);
    DROP(image->texture);
    image->w = image->h = 0;
}

static HRESULT image_size(Capture *c, Image *image, int w, int h, UINT bind, BOOL staging)
{
    if (image->texture && image->w == w && image->h == h) return S_OK;
    release_image(image);
    D3D11_TEXTURE2D_DESC desc = {0};
    desc.Width = w;
    desc.Height = h;
    desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
    desc.Format = FORMAT;
    desc.Usage = staging ? D3D11_USAGE_STAGING : D3D11_USAGE_DEFAULT;
    desc.BindFlags = bind;
    desc.CPUAccessFlags = staging ? D3D11_CPU_ACCESS_READ : 0;
    HRESULT hr = ID3D11Device_CreateTexture2D(c->device, &desc, NULL, &image->texture);
    if (SUCCEEDED(hr) && (bind & D3D11_BIND_SHADER_RESOURCE))
        hr = ID3D11Device_CreateShaderResourceView(c->device, (ID3D11Resource *)image->texture, NULL, &image->source);
    if (SUCCEEDED(hr) && (bind & D3D11_BIND_RENDER_TARGET))
        hr = ID3D11Device_CreateRenderTargetView(c->device, (ID3D11Resource *)image->texture, NULL, &image->target);
    if (FAILED(hr)) {
        release_image(image);
    } else {
        image->w = w;
        image->h = h;
    }
    return hr;
}

static void close_runtime(IUnknown *value)
{
    IUnknown *closing = NULL;
    if (value && SUCCEEDED(IUnknown_QueryInterface(value, &closable, (void **)&closing))) {
        VT(Closable, closing)->close(closing);
        DROP(closing);
    }
}

EXPORT void GpuClose(Capture *c)
{
    if (!c) return;
    close_runtime(c->session);
    close_runtime(c->pool);
    DROP(c->session);
    DROP(c->pool);
    DROP(c->runtimeDevice);
    if (c->context) ID3D11DeviceContext_ClearState(c->context);
    release_image(&c->staging);
    release_image(&c->scan);
    release_image(&c->snapshot);
    release_image(&c->overlay);
    release_image(&c->video);
    DROP(c->screen);
    DROP(c->swap);
    DROP(c->pixel);
    DROP(c->vertex);
    DROP(c->sampler);
    DROP(c->blend);
    DROP(c->context);
    DROP(c->device);
    if (c->initialized) closeRuntime();
    free(c);
}

static HRESULT activation(const wchar_t *name, REFIID id, void **object)
{
    HSTRING value = NULL;
    HRESULT hr = createString(name, (UINT32)wcslen(name), &value);
    if (SUCCEEDED(hr)) hr = getFactory(value, id, object);
    if (value) deleteString(value);
    return hr;
}

static HRESULT setup_shaders(Capture *c)
{
    static const char code[] =
        "struct V { float4 p:SV_POSITION; float2 uv:TEXCOORD0; };"
        "V vs(uint i:SV_VertexID) { V o; o.uv=float2((i<<1)&2,i&2);"
        "o.p=float4(o.uv*float2(2,-2)+float2(-1,1),0,1); return o; }"
        "Texture2D tex:register(t0); SamplerState sampleState:register(s0);"
        "float4 ps(V i):SV_TARGET { return tex.Sample(sampleState,i.uv); }";
    ID3DBlob *vertex = NULL, *pixel = NULL;
    HRESULT hr;
    CHECK(D3DCompile(code, sizeof code - 1, NULL, NULL, NULL, "vs", "vs_4_0", 0, 0, &vertex, NULL));
    CHECK(D3DCompile(code, sizeof code - 1, NULL, NULL, NULL, "ps", "ps_4_0", 0, 0, &pixel, NULL));
    CHECK(ID3D11Device_CreateVertexShader(c->device, ID3D10Blob_GetBufferPointer(vertex),
          ID3D10Blob_GetBufferSize(vertex), NULL, &c->vertex));
    CHECK(ID3D11Device_CreatePixelShader(c->device, ID3D10Blob_GetBufferPointer(pixel),
          ID3D10Blob_GetBufferSize(pixel), NULL, &c->pixel));
    D3D11_SAMPLER_DESC sampler = {0};
    sampler.Filter = D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT;
    sampler.AddressU = sampler.AddressV = sampler.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
    sampler.ComparisonFunc = D3D11_COMPARISON_NEVER;
    CHECK(ID3D11Device_CreateSamplerState(c->device, &sampler, &c->sampler));
    D3D11_BLEND_DESC blend = {0};
    D3D11_RENDER_TARGET_BLEND_DESC *target = &blend.RenderTarget[0];
    target->BlendEnable = TRUE;
    target->SrcBlend = target->SrcBlendAlpha = D3D11_BLEND_ONE;
    target->DestBlend = target->DestBlendAlpha = D3D11_BLEND_INV_SRC_ALPHA;
    target->BlendOp = target->BlendOpAlpha = D3D11_BLEND_OP_ADD;
    target->RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;
    CHECK(ID3D11Device_CreateBlendState(c->device, &blend, &c->blend));
done:
    DROP(vertex);
    DROP(pixel);
    return hr;
}

EXPORT HRESULT GpuOpen(HWND game, HWND window, Capture **out)
{
    *out = NULL;
    Capture *c = calloc(1, sizeof *c);
    if (!c) return E_OUTOFMEMORY;
    c->game = game;
    c->window = window;
    IUnknown *interop = NULL, *item = NULL, *factory = NULL, *cursor = NULL;
    IDXGIDevice *dxgi = NULL;
    IDXGIAdapter *adapter = NULL;
    IDXGIFactory2 *graphics = NULL;
    HMODULE combase = GetModuleHandleW(L"combase.dll");
    initializeRuntime = (__typeof__(initializeRuntime))GetProcAddress(combase, "RoInitialize");
    closeRuntime = (__typeof__(closeRuntime))GetProcAddress(combase, "RoUninitialize");
    getFactory = (__typeof__(getFactory))GetProcAddress(combase, "RoGetActivationFactory");
    createString = (__typeof__(createString))GetProcAddress(combase, "WindowsCreateString");
    deleteString = (__typeof__(deleteString))GetProcAddress(combase, "WindowsDeleteString");
    HRESULT hr = E_NOINTERFACE;
    if (!initializeRuntime || !closeRuntime || !getFactory || !createString || !deleteString) goto done;
    hr = initializeRuntime(RO_INIT_SINGLETHREADED);
    if (SUCCEEDED(hr)) c->initialized = TRUE;
    else if (hr != RPC_E_CHANGED_MODE) goto done;
    CHECK(D3D11CreateDevice(NULL, D3D_DRIVER_TYPE_HARDWARE, NULL, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
          NULL, 0, D3D11_SDK_VERSION, &c->device, NULL, &c->context));
    CHECK(ID3D11Device_QueryInterface(c->device, &IID_IDXGIDevice, (void **)&dxgi));
    CHECK(IDXGIDevice_GetAdapter(dxgi, &adapter));
    CHECK(IDXGIAdapter_GetParent(adapter, &IID_IDXGIFactory2, (void **)&graphics));
    DXGI_SWAP_CHAIN_DESC1 swap = {0};
    swap.Format = FORMAT;
    swap.SampleDesc.Count = 1;
    swap.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    swap.BufferCount = 2;
    swap.Scaling = DXGI_SCALING_STRETCH;
    swap.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
    swap.AlphaMode = DXGI_ALPHA_MODE_IGNORE;
    CHECK(IDXGIFactory2_CreateSwapChainForHwnd(graphics, (IUnknown *)c->device, window,
          &swap, NULL, NULL, &c->swap));
    IDXGIFactory2_MakeWindowAssociation(graphics, window, DXGI_MWA_NO_ALT_ENTER);
    IDXGIDevice_SetGPUThreadPriority(dxgi, 0);
    IDXGIDevice1 *queue = NULL;
    if (SUCCEEDED(IDXGIDevice_QueryInterface(dxgi, &IID_IDXGIDevice1, (void **)&queue))) {
        IDXGIDevice1_SetMaximumFrameLatency(queue, 1);
        DROP(queue);
    }
    CHECK(setup_shaders(c));
    CHECK(CreateDirect3D11DeviceFromDXGIDevice(dxgi, &c->runtimeDevice));
    CHECK(activation(L"Windows.Graphics.Capture.GraphicsCaptureItem", &itemInterop, (void **)&interop));
    CHECK(VT(ItemInterop, interop)->window(interop, game, &itemId, (void **)&item));
    CHECK(VT(CaptureItem, item)->size(item, &c->poolSize));
    CHECK(activation(L"Windows.Graphics.Capture.Direct3D11CaptureFramePool", &poolId, (void **)&factory));
    CHECK(VT(PoolFactory, factory)->create(factory, c->runtimeDevice, FORMAT, 2, c->poolSize, (void **)&c->pool));
    CHECK(VT(FramePool, c->pool)->session(c->pool, item, (void **)&c->session));
    if (SUCCEEDED(IUnknown_QueryInterface(c->session, &cursorId, (void **)&cursor)))
        VT(SessionCursor, cursor)->cursor(cursor, FALSE);
    CHECK(VT(Session, c->session)->start(c->session));
done:
    DROP(cursor);
    DROP(factory);
    DROP(item);
    DROP(interop);
    DROP(graphics);
    DROP(adapter);
    DROP(dxgi);
    if (SUCCEEDED(hr)) *out = c;
    else GpuClose(c);
    return hr;
}

static D3D11_BOX client_box(Capture *c, Size size)
{
    D3D11_BOX full = {0, 0, 0, size.w, size.h, 1};
    RECT client, frame;
    POINT origin = {0, 0};
    if (!GetClientRect(c->game, &client) || !ClientToScreen(c->game, &origin) ||
        (client.right == size.w && client.bottom == size.h)) return full;
    if (FAILED(DwmGetWindowAttribute(c->game, DWMWA_EXTENDED_FRAME_BOUNDS, &frame, sizeof frame)) ||
        frame.right - frame.left != size.w || frame.bottom - frame.top != size.h) {
        if (!GetWindowRect(c->game, &frame) || frame.right - frame.left != size.w ||
            frame.bottom - frame.top != size.h) return full;
    }
    int x = origin.x - frame.left, y = origin.y - frame.top;
    if (x < 0 || y < 0 || client.right <= 0 || client.bottom <= 0 ||
        x + client.right > size.w || y + client.bottom > size.h) return full;
    return (D3D11_BOX){x, y, 0, x + client.right, y + client.bottom, 1};
}

EXPORT int GpuPoll(Capture *c, int *width, int *height)
{
    IUnknown *frame = NULL, *surface = NULL, *access = NULL;
    ID3D11Texture2D *texture = NULL;
    Size size = {0};
    HRESULT hr;
    int result = 0;
    if (!IsWindow(c->game)) return -1;
    // Keep the most recent queued frame and return older buffers immediately.
    for (int i = 0; i < 2; i++) {
        IUnknown *next = NULL;
        CHECK(VT(FramePool, c->pool)->next(c->pool, (void **)&next));
        if (!next) break;
        close_runtime(frame);
        DROP(frame);
        frame = next;
    }
    if (!frame) return 0;
    CHECK(VT(Frame, frame)->size(frame, &size));
    if (size.w <= 0 || size.h <= 0) goto done;
    if (size.w == c->poolSize.w && size.h == c->poolSize.h) {
        CHECK(VT(Frame, frame)->surface(frame, (void **)&surface));
        CHECK(IUnknown_QueryInterface(surface, &dxgiAccess, (void **)&access));
        CHECK(VT(DxgiAccess, access)->texture(access, &IID_ID3D11Texture2D, (void **)&texture));
        D3D11_BOX box = client_box(c, size);
        CHECK(image_size(c, &c->video, box.right - box.left, box.bottom - box.top, D3D11_BIND_SHADER_RESOURCE, FALSE));
        ID3D11DeviceContext_CopySubresourceRegion(c->context, (ID3D11Resource *)c->video.texture, 0,
            0, 0, 0, (ID3D11Resource *)texture, 0, &box);
        c->videoTime = 0;
        VT(Frame, frame)->time(frame, &c->videoTime);
        *width = c->video.w;
        *height = c->video.h;
        result = 1;
    }
done:
    DROP(texture);
    DROP(access);
    DROP(surface);
    close_runtime(frame);
    DROP(frame);
    if (SUCCEEDED(hr) && size.w > 0 && size.h > 0 &&
        (size.w != c->poolSize.w || size.h != c->poolSize.h)) {
        hr = VT(FramePool, c->pool)->recreate(c->pool, c->runtimeDevice, FORMAT, 2, size);
        if (SUCCEEDED(hr)) c->poolSize = size;
    }
    return FAILED(hr) ? -1 : result;
}

static void draw(Capture *c, Image *image, ID3D11RenderTargetView *target,
                 int x, int y, int w, int h, ID3D11BlendState *blend)
{
    ID3D11DeviceContext *ctx = c->context;
    D3D11_VIEWPORT viewport = {(float)x, (float)y, (float)w, (float)h, 0, 1};
    ID3D11DeviceContext_OMSetRenderTargets(ctx, 1, &target, NULL);
    ID3D11DeviceContext_OMSetBlendState(ctx, blend, NULL, UINT_MAX);
    ID3D11DeviceContext_RSSetViewports(ctx, 1, &viewport);
    ID3D11DeviceContext_IASetPrimitiveTopology(ctx, D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    ID3D11DeviceContext_VSSetShader(ctx, c->vertex, NULL, 0);
    ID3D11DeviceContext_PSSetShader(ctx, c->pixel, NULL, 0);
    ID3D11DeviceContext_PSSetSamplers(ctx, 0, 1, &c->sampler);
    ID3D11DeviceContext_PSSetShaderResources(ctx, 0, 1, &image->source);
    ID3D11DeviceContext_Draw(ctx, 3, 0);
    ID3D11ShaderResourceView *none = NULL;
    ID3D11DeviceContext_PSSetShaderResources(ctx, 0, 1, &none);
    ID3D11DeviceContext_OMSetRenderTargets(ctx, 0, NULL, NULL);
}

EXPORT HRESULT GpuOverlay(Capture *c, const void *pixels, int w, int h, int stride)
{
    HRESULT hr = image_size(c, &c->overlay, w, h, D3D11_BIND_SHADER_RESOURCE, FALSE);
    if (SUCCEEDED(hr))
        ID3D11DeviceContext_UpdateSubresource(c->context, (ID3D11Resource *)c->overlay.texture,
            0, NULL, pixels, stride, 0);
    return hr;
}

EXPORT int GpuPresent(Capture *c, int x, int y, int w, int h)
{
    RECT bounds;
    if (!GetClientRect(c->window, &bounds) || bounds.right <= 0 || bounds.bottom <= 0 || !c->video.source)
        return 0;
    if (bounds.right != c->windowW || bounds.bottom != c->windowH || !c->screen) {
        DROP(c->screen);
        if (FAILED(IDXGISwapChain1_ResizeBuffers(c->swap, 0, bounds.right, bounds.bottom, FORMAT, 0))) return -1;
        ID3D11Texture2D *back = NULL;
        HRESULT hr = IDXGISwapChain1_GetBuffer(c->swap, 0, &IID_ID3D11Texture2D, (void **)&back);
        if (SUCCEEDED(hr))
            hr = ID3D11Device_CreateRenderTargetView(c->device, (ID3D11Resource *)back, NULL, &c->screen);
        DROP(back);
        if (FAILED(hr)) return -1;
        c->windowW = bounds.right;
        c->windowH = bounds.bottom;
    }
    const float dark[4] = {.02f, .04f, .02f, 1.f};
    ID3D11DeviceContext_ClearRenderTargetView(c->context, c->screen, dark);
    draw(c, &c->video, c->screen, x, y, w, h, NULL);
    if (c->overlay.w == c->windowW && c->overlay.h == c->windowH)
        draw(c, &c->overlay, c->screen, 0, 0, c->windowW, c->windowH, c->blend);
    HRESULT hr = IDXGISwapChain1_Present(c->swap, 0, DXGI_PRESENT_DO_NOT_WAIT);
    if (hr == DXGI_ERROR_WAS_STILL_DRAWING || hr == DXGI_STATUS_OCCLUDED) return 0;
    return FAILED(hr) ? -1 : 1;
}

EXPORT int GpuReadStart(Capture *c, int scan, int x, int y, int w, int h, int *dimensions)
{
    c->reading = 0;
    HRESULT hr;
    Image *source;
    if (scan) {
        if (!c->video.texture) return -1;
        dimensions[0] = c->video.w;
        dimensions[1] = c->video.h;
        CHECK(image_size(c, &c->snapshot, c->video.w, c->video.h, D3D11_BIND_SHADER_RESOURCE, FALSE));
        ID3D11DeviceContext_CopyResource(c->context, (ID3D11Resource *)c->snapshot.texture,
            (ID3D11Resource *)c->video.texture);
        c->snapshotTime = c->videoTime;
        int edge = max(c->video.w, c->video.h);
        w = edge <= 1280 ? c->video.w : max(1, (c->video.w * 1280 + edge / 2) / edge);
        h = edge <= 1280 ? c->video.h : max(1, (c->video.h * 1280 + edge / 2) / edge);
        CHECK(image_size(c, &c->scan, w, h, D3D11_BIND_RENDER_TARGET, FALSE));
        draw(c, &c->snapshot, c->scan.target, 0, 0, w, h, NULL);
        x = y = 0;
        source = &c->scan;
    } else {
        source = &c->snapshot;
        if (!source->texture || x < 0 || y < 0 || w <= 0 || h <= 0 || x > source->w || y > source->h ||
            w > source->w - x || h > source->h - y || (uint64_t)w * h > 8192ULL * 4320) return -1;
        dimensions[0] = source->w;
        dimensions[1] = source->h;
    }
    CHECK(image_size(c, &c->staging, w, h, 0, TRUE));
    D3D11_BOX box = {x, y, 0, x + w, y + h, 1};
    ID3D11DeviceContext_CopySubresourceRegion(c->context, (ID3D11Resource *)c->staging.texture,
        0, 0, 0, 0, (ID3D11Resource *)source->texture, 0, &box);
    ID3D11DeviceContext_Flush(c->context);
    dimensions[2] = w;
    dimensions[3] = h;
    c->reading = 1;
    return 1;
done:
    return -1;
}

EXPORT INT64 GpuSnapshotTime(Capture *c)
{
    return c->snapshotTime;
}

EXPORT int GpuReadFinish(Capture *c, unsigned char *destination)
{
    if (!c->reading) return -1;
    D3D11_MAPPED_SUBRESOURCE map;
    ID3D11Resource *resource = (ID3D11Resource *)c->staging.texture;
    HRESULT hr = ID3D11DeviceContext_Map(c->context, resource, 0,
        D3D11_MAP_READ, D3D11_MAP_FLAG_DO_NOT_WAIT, &map);
    if (hr == DXGI_ERROR_WAS_STILL_DRAWING) return 0;
    c->reading = 0;
    if (FAILED(hr)) return -1;
    unsigned int bytes = c->staging.w * 4;
    for (int y = 0; y < c->staging.h; y++)
        memcpy(destination + (size_t)y * bytes, (unsigned char *)map.pData + (size_t)y * map.RowPitch, bytes);
    ID3D11DeviceContext_Unmap(c->context, resource, 0);
    return 1;
}
