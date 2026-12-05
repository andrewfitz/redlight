#include <d3d11.h>
#include <dwmapi.h>
#include <dxgi1_6.h>
#include <roapi.h>
#include <windows.graphics.capture.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <wrl/client.h>
#include <wrl/wrappers/corewrappers.h>

#include <chrono>
#include <cstdint>
#include <iostream>
#include <string_view>

using Microsoft::WRL::ComPtr;
using Microsoft::WRL::Wrappers::HStringReference;
namespace Capture = ABI::Windows::Graphics::Capture;
namespace DirectX = ABI::Windows::Graphics::DirectX;

namespace {
constexpr DWORD ExcludeFromCapture = 0x11;
constexpr COLORREF BackgroundA = RGB(28, 130, 231);
constexpr COLORREF BackgroundB = RGB(129, 41, 99);
constexpr COLORREF OverlayMarker = RGB(245, 88, 37);

std::ostream& LogFailure(const char* operation, HRESULT status)
{
    return std::cout << operation << "=0x" << std::hex << static_cast<uint32_t>(status) << std::dec << '\n';
}

struct Window {
    HWND handle{};
    Window(LONG x, LONG y, COLORREF color, bool excluded)
    {
        handle = CreateWindowExW(WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW |
            (excluded ? WS_EX_LAYERED | WS_EX_TRANSPARENT : 0), L"RedlightGpuProbe",
            L"", WS_POPUP, x, y, 48, 48, nullptr, nullptr, GetModuleHandleW(nullptr), nullptr);
        if (handle) {
            SetWindowLongPtrW(handle, GWLP_USERDATA, color);
            DWORD affinity{};
            if (excluded && (!SetLayeredWindowAttributes(handle, 0, 255, LWA_ALPHA) ||
                !SetWindowDisplayAffinity(handle, ExcludeFromCapture) ||
                !GetWindowDisplayAffinity(handle, &affinity) || affinity != ExcludeFromCapture)) {
                DestroyWindow(handle);
                handle = nullptr;
            }
        }
    }

    Window(const Window&) = delete;
    Window& operator=(const Window&) = delete;
    ~Window() { if (handle) DestroyWindow(handle); }

    void Show() const
    {
        ShowWindow(handle, SW_SHOWNOACTIVATE);
        UpdateWindow(handle);
    }
};

LRESULT CALLBACK WindowProc(HWND window, UINT message, WPARAM wparam, LPARAM lparam)
{
    if (message == WM_NCHITTEST)
        return HTTRANSPARENT;
    if (message == WM_PAINT) {
        PAINTSTRUCT paint{};
        HDC dc = BeginPaint(window, &paint);
        const auto color = static_cast<COLORREF>(GetWindowLongPtrW(window, GWLP_USERDATA));
        SetDCBrushColor(dc, color);
        FillRect(dc, &paint.rcPaint, static_cast<HBRUSH>(GetStockObject(DC_BRUSH)));
        EndPaint(window, &paint);
        return 0;
    }
    return DefWindowProcW(window, message, wparam, lparam);
}

enum class FrameResult { Match, Timeout, Protected, Failure };

HRESULT Sample(ID3D11DeviceContext& context, ID3D11Texture2D& readback,
    ID3D11Texture2D& frame, unsigned x, unsigned y, COLORREF& observed)
{
    D3D11_TEXTURE2D_DESC description{};
    frame.GetDesc(&description);
    if (description.Format != DXGI_FORMAT_B8G8R8A8_UNORM ||
        x >= description.Width || y >= description.Height)
        return E_UNEXPECTED;
    const D3D11_BOX pixel{x, y, 0, x + 1, y + 1, 1};
    context.CopySubresourceRegion(&readback, 0, 0, 0, 0, &frame, 0, &pixel);
    D3D11_MAPPED_SUBRESOURCE mapped{};
    const HRESULT result = context.Map(&readback, 0, D3D11_MAP_READ, 0, &mapped);
    if (FAILED(result))
        return result;
    const auto* bgra = static_cast<const uint8_t*>(mapped.pData);
    observed = RGB(bgra[2], bgra[1], bgra[0]);
    context.Unmap(&readback, 0);
    return S_OK;
}

FrameResult WaitForColor(IDXGIOutputDuplication& duplication, ID3D11DeviceContext& context,
    ID3D11Texture2D& readback, COLORREF expected, unsigned x, unsigned y)
{
    const auto deadline = GetTickCount64() + 750;
    while (GetTickCount64() < deadline) {
        DXGI_OUTDUPL_FRAME_INFO info{};
        ComPtr<IDXGIResource> resource;
        HRESULT result = duplication.AcquireNextFrame(50, &info, &resource);
        if (result == DXGI_ERROR_WAIT_TIMEOUT)
            continue;
        if (FAILED(result)) {
            LogFailure("AcquireNextFrame", result);
            return FrameResult::Failure;
        }

        if (info.ProtectedContentMaskedOut) {
            duplication.ReleaseFrame();
            return FrameResult::Protected;
        }
        ComPtr<ID3D11Texture2D> frame;
        COLORREF observed{};
        result = resource.As(&frame);
        if (SUCCEEDED(result))
            result = Sample(context, readback, *frame.Get(), x, y, observed);
        const HRESULT released = duplication.ReleaseFrame();
        if (FAILED(result) || FAILED(released)) {
            LogFailure("Read frame", FAILED(result) ? result : released);
            return FrameResult::Failure;
        }

        if (observed == expected)
            return FrameResult::Match;
    }
    return FrameResult::Timeout;
}

void CloseCapture(IUnknown* object)
{
    ComPtr<ABI::Windows::Foundation::IClosable> closable;
    if (object && SUCCEEDED(object->QueryInterface(IID_PPV_ARGS(&closable))))
        closable->Close();
}

struct CaptureSession {
    ComPtr<Capture::IDirect3D11CaptureFramePool> pool;
    ComPtr<Capture::IGraphicsCaptureSession> session;

    ~CaptureSession()
    {
        CloseCapture(session.Get());
        CloseCapture(pool.Get());
    }

    HRESULT Start(HMONITOR monitor, ID3D11Device& device)
    {
        ComPtr<IGraphicsCaptureItemInterop> itemFactory;
        HRESULT result = RoGetActivationFactory(HStringReference(
            RuntimeClass_Windows_Graphics_Capture_GraphicsCaptureItem).Get(), IID_PPV_ARGS(&itemFactory));
        if (FAILED(result))
            return result;
        ComPtr<Capture::IGraphicsCaptureItem> item;
        result = itemFactory->CreateForMonitor(monitor, IID_PPV_ARGS(&item));
        if (FAILED(result))
            return result;
        ABI::Windows::Graphics::SizeInt32 size{};
        result = item->get_Size(&size);
        if (FAILED(result) || size.Width < 80 || size.Height < 80)
            return FAILED(result) ? result : E_UNEXPECTED;

        ComPtr<IDXGIDevice> dxgi;
        ComPtr<IInspectable> inspectable;
        ComPtr<DirectX::Direct3D11::IDirect3DDevice> graphics;
        result = device.QueryInterface(IID_PPV_ARGS(&dxgi));
        if (SUCCEEDED(result))
            result = CreateDirect3D11DeviceFromDXGIDevice(dxgi.Get(), &inspectable);
        if (SUCCEEDED(result))
            result = inspectable.As(&graphics);
        if (FAILED(result))
            return result;
        ComPtr<Capture::IDirect3D11CaptureFramePoolStatics2> frameFactory;
        result = RoGetActivationFactory(HStringReference(
            RuntimeClass_Windows_Graphics_Capture_Direct3D11CaptureFramePool).Get(),
            IID_PPV_ARGS(&frameFactory));
        if (SUCCEEDED(result))
            result = frameFactory->CreateFreeThreaded(graphics.Get(),
                DirectX::DirectXPixelFormat_B8G8R8A8UIntNormalized, 2, size, &pool);
        if (SUCCEEDED(result))
            result = pool->CreateCaptureSession(item.Get(), &session);
        ComPtr<Capture::IGraphicsCaptureSession2> cursorOption;
        if (SUCCEEDED(result))
            result = session.As(&cursorOption);
        if (SUCCEEDED(result))
            result = cursorOption->put_IsCursorCaptureEnabled(false);
        if (SUCCEEDED(result))
            result = session->StartCapture();
        return result;
    }

    FrameResult WaitForColor(ID3D11DeviceContext& context, ID3D11Texture2D& readback,
        COLORREF expected, unsigned x, unsigned y)
    {
        const auto deadline = GetTickCount64() + 750;
        while (GetTickCount64() < deadline) {
            ComPtr<Capture::IDirect3D11CaptureFrame> captured;
            HRESULT result = pool->TryGetNextFrame(&captured);
            if (SUCCEEDED(result) && !captured) {
                Sleep(5);
                continue;
            }
            ComPtr<DirectX::Direct3D11::IDirect3DSurface> surface;
            ComPtr<Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess> access;
            ComPtr<ID3D11Texture2D> frame;
            COLORREF observed{};
            if (SUCCEEDED(result))
                result = captured->get_Surface(&surface);
            if (SUCCEEDED(result))
                result = surface.As(&access);
            if (SUCCEEDED(result))
                result = access->GetInterface(IID_PPV_ARGS(&frame));
            if (SUCCEEDED(result))
                result = Sample(context, readback, *frame.Get(), x, y, observed);
            CloseCapture(captured.Get());
            if (FAILED(result)) {
                LogFailure("Read Graphics Capture frame", result);
                return FrameResult::Failure;
            }
            if (observed == expected)
                return FrameResult::Match;
        }
        return FrameResult::Timeout;
    }
};

int Probe(IDXGIAdapter1& adapter, IDXGIOutput& output, bool useWgc)
{
    DXGI_OUTPUT_DESC desc{};
    HRESULT status = output.GetDesc(&desc);
    if (FAILED(status) || !desc.AttachedToDesktop)
        return 1;
    std::wcout << desc.DeviceName << L'\n';
    ComPtr<IDXGIOutput6> output6;
    status = output.QueryInterface(IID_PPV_ARGS(&output6));
    DXGI_OUTPUT_DESC1 color{};
    if (FAILED(status) || FAILED(output6->GetDesc1(&color)) ||
        color.ColorSpace != DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709 ||
        desc.Rotation != DXGI_MODE_ROTATION_IDENTITY) {
        std::cout << "Skipped output without verified SDR mode and identity rotation\n";
        return 1;
    }

    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    status = D3D11CreateDevice(&adapter, D3D_DRIVER_TYPE_UNKNOWN, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
        nullptr, 0, D3D11_SDK_VERSION, &device, nullptr, &context);
    if (FAILED(status)) {
        LogFailure("Create output D3D11 device", status);
        return 1;
    }

    ComPtr<IDXGIOutputDuplication> duplication;
    CaptureSession captureSession;
    if (useWgc) {
        status = captureSession.Start(desc.Monitor, *device.Get());
        if (FAILED(status)) {
            LogFailure("Start Windows Graphics Capture", status);
            return 1;
        }
    } else {
        ComPtr<IDXGIOutput1> output1;
        status = output.QueryInterface(IID_PPV_ARGS(&output1));
        if (SUCCEEDED(status))
            status = output1->DuplicateOutput(device.Get(), &duplication);
        if (FAILED(status)) {
            LogFailure("DuplicateOutput", status);
            return 1;
        }
        DXGI_OUTDUPL_DESC capture{};
        duplication->GetDesc(&capture);
        if (capture.ModeDesc.Format != DXGI_FORMAT_B8G8R8A8_UNORM ||
            capture.ModeDesc.Width < 80 || capture.ModeDesc.Height < 80)
            return 1;
    }

    D3D11_TEXTURE2D_DESC pixel{};
    pixel.Width = pixel.Height = pixel.ArraySize = pixel.MipLevels = pixel.SampleDesc.Count = 1;
    pixel.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    pixel.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    pixel.Usage = D3D11_USAGE_STAGING;
    ComPtr<ID3D11Texture2D> readback;
    status = device->CreateTexture2D(&pixel, nullptr, &readback);
    if (FAILED(status)) {
        LogFailure("Create readback", status);
        return 1;
    }
    const auto waitForColor = [&](COLORREF expected) {
        return useWgc
            ? captureSession.WaitForColor(*context.Get(), *readback.Get(), expected, 56, 56)
            : WaitForColor(*duplication.Get(), *context.Get(), *readback.Get(), expected, 56, 56);
    };

    const LONG x = desc.DesktopCoordinates.left + 32;
    const LONG y = desc.DesktopCoordinates.top + 32;
    Window background(x, y, BackgroundA, false);
    if (!background.handle)
        return 1;
    background.Show();
    if (waitForColor(BackgroundA) != FrameResult::Match) {
        std::cout << "Could not capture initial test swatch\n";
        return 1;
    }

    Window overlay(x, y, OverlayMarker, true);
    if (!overlay.handle) {
        std::cout << "Could not verify capture exclusion\n";
        return 1;
    }
    overlay.Show();
    status = DwmFlush();
    if (FAILED(status)) {
        LogFailure("DwmFlush", status);
        return 1;
    }

    SetWindowLongPtrW(background.handle, GWLP_USERDATA, BackgroundB);
    InvalidateRect(background.handle, nullptr, FALSE);
    const auto start = std::chrono::steady_clock::now();
    UpdateWindow(background.handle);
    const auto result = waitForColor(BackgroundB);
    if (result == FrameResult::Match) {
        const std::chrono::duration<double, std::milli> elapsed =
            std::chrono::steady_clock::now() - start;
        std::cout << "Fresh underlying swatch captured through excluded window in "
                  << elapsed.count() << " ms\n";
        return 0;
    }
    std::cout << "Fresh underlying swatch unavailable, result=" << static_cast<int>(result) << '\n';
    return 1;
}
} // namespace

int Run(bool useWgc)
{
    if (!SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2)) {
        std::cout << "Could not verify per-monitor DPI coordinates\n";
        return 1;
    }
    WNDCLASSW window{};
    window.lpfnWndProc = WindowProc;
    window.hInstance = GetModuleHandleW(nullptr);
    window.lpszClassName = L"RedlightGpuProbe";
    if (!RegisterClassW(&window))
        return 1;

    ComPtr<IDXGIFactory1> factory;
    HRESULT result = CreateDXGIFactory1(IID_PPV_ARGS(&factory));
    if (FAILED(result)) {
        LogFailure("CreateDXGIFactory1", result);
        return 1;
    }
    unsigned tested = 0;
    unsigned failed = 0;
    for (UINT index = 0; ; ++index) {
        ComPtr<IDXGIAdapter1> adapter;
        result = factory->EnumAdapters1(index, &adapter);
        if (result == DXGI_ERROR_NOT_FOUND)
            break;
        if (FAILED(result)) {
            LogFailure("EnumAdapters1", result);
            return 1;
        }
        DXGI_ADAPTER_DESC1 description{};
        if (FAILED(adapter->GetDesc1(&description)))
            return 1;
        std::wcout << L"Adapter " << description.Description << L" flags=" << description.Flags << L'\n';
        for (UINT outputIndex = 0; ; ++outputIndex) {
            ComPtr<IDXGIOutput> output;
            result = adapter->EnumOutputs(outputIndex, &output);
            if (result == DXGI_ERROR_NOT_FOUND)
                break;
            if (FAILED(result)) {
                LogFailure("EnumOutputs", result);
                return 1;
            }
            ++tested;
            failed += Probe(*adapter.Get(), *output.Get(), useWgc);
        }
    }
    std::cout << "Outputs tested=" << tested << " failures=" << failed << '\n';
    return tested > 0 && failed == 0 ? 0 : 1;
}

int main(int argc, char** argv)
{
    const bool useWgc = argc == 2 && std::string_view(argv[1]) == "--wgc";
    if (argc > 1 && !useWgc) {
        std::cerr << "Usage: redlight-capture-probe [--wgc]\n";
        return 2;
    }
    if (!useWgc)
        return Run(false);
    const HRESULT initialized = RoInitialize(RO_INIT_MULTITHREADED);
    if (FAILED(initialized)) {
        LogFailure("RoInitialize", initialized);
        return 1;
    }
    const int result = Run(true);
    RoUninitialize();
    return result;
}
