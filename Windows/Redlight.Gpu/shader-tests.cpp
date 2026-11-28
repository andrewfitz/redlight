#include <d3d11.h>
#include <d3dcompiler.h>
#include <wrl/client.h>

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <iterator>
#include <sstream>
#include <stdexcept>
#include <vector>

using Microsoft::WRL::ComPtr;

namespace {
constexpr unsigned Width = 256;
constexpr unsigned Height = 4;
using Pixel = std::array<uint8_t, 4>;
using FloatPixel = std::array<float, 4>;
using TestImage = std::array<Pixel, Width * Height>;
using Ramp = std::array<uint16_t, 3 * Width>;

void Check(HRESULT hr, const char* operation)
{
    if (SUCCEEDED(hr))
        return;
    std::ostringstream error;
    error << operation << " failed with HRESULT 0x" << std::hex << static_cast<uint32_t>(hr);
    throw std::runtime_error(error.str());
}

std::vector<char> ReadBytes(const std::filesystem::path& path)
{
    std::ifstream stream(path, std::ios::binary);
    if (!stream)
        throw std::runtime_error("Could not open " + path.string());
    return {std::istreambuf_iterator<char>(stream), std::istreambuf_iterator<char>()};
}

Ramp ReadRamp(const std::filesystem::path& path)
{
    auto bytes = ReadBytes(path);
    Ramp ramp{};
    if (bytes.size() != 2 * ramp.size())
        throw std::runtime_error("Incorrect ramp size for " + path.string());
    for (size_t i = 0; i < ramp.size(); ++i)
        ramp[i] = static_cast<uint8_t>(bytes[2 * i]) |
                  (static_cast<uint16_t>(static_cast<uint8_t>(bytes[2 * i + 1])) << 8);
    return ramp;
}

ComPtr<ID3DBlob> Compile(const std::vector<char>& shader, const char* entry, const char* profile)
{
    ComPtr<ID3DBlob> result, messages;
    const HRESULT status = D3DCompile(shader.data(), shader.size(), "Filter.hlsl", nullptr, nullptr,
        entry, profile, D3DCOMPILE_ENABLE_STRICTNESS | D3DCOMPILE_WARNINGS_ARE_ERRORS, 0, &result, &messages);
    if (FAILED(status) && messages)
        std::cerr.write(static_cast<const char*>(messages->GetBufferPointer()), messages->GetBufferSize());
    Check(status, entry);
    return result;
}

struct Renderer {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<ID3D11Buffer> parameters;
    ComPtr<ID3D11Texture2D> target, staging;

    Renderer(const std::vector<char>& shader, D3D_DRIVER_TYPE driver)
    {
        Check(D3D11CreateDevice(nullptr, driver, nullptr, 0, nullptr, 0,
            D3D11_SDK_VERSION, &device, nullptr, &context), "D3D11CreateDevice");
        ComPtr<IDXGIDevice> dxgi;
        ComPtr<IDXGIAdapter> adapter;
        Check(device.As(&dxgi), "Query IDXGIDevice");
        Check(dxgi->GetAdapter(&adapter), "GetAdapter");
        DXGI_ADAPTER_DESC adapterDescription{};
        Check(adapter->GetDesc(&adapterDescription), "Get adapter description");
        std::wcout << L"Adapter " << adapterDescription.Description << L'\n';

        ComPtr<ID3D11VertexShader> vertex;
        ComPtr<ID3D11PixelShader> pixel;
        auto vs = Compile(shader, "FullscreenTriangle", "vs_4_0");
        auto ps = Compile(shader, "ApplyFilter", "ps_4_0");
        Check(device->CreateVertexShader(vs->GetBufferPointer(), vs->GetBufferSize(),
            nullptr, &vertex), "CreateVertexShader");
        Check(device->CreatePixelShader(ps->GetBufferPointer(), ps->GetBufferSize(),
            nullptr, &pixel), "CreatePixelShader");
        context->VSSetShader(vertex.Get(), nullptr, 0);
        context->PSSetShader(pixel.Get(), nullptr, 0);
        context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        D3D11_BUFFER_DESC buffer{};
        buffer.ByteWidth = sizeof(FloatPixel);
        buffer.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        Check(device->CreateBuffer(&buffer, nullptr, &parameters), "CreateBuffer");
        context->PSSetConstantBuffers(0, 1, parameters.GetAddressOf());

        target = Texture(Width, Height, DXGI_FORMAT_R32G32B32A32_FLOAT,
            D3D11_BIND_RENDER_TARGET, D3D11_USAGE_DEFAULT, 0, nullptr);
        staging = Texture(Width, Height, DXGI_FORMAT_R32G32B32A32_FLOAT,
            0, D3D11_USAGE_STAGING, D3D11_CPU_ACCESS_READ, nullptr);
        ComPtr<ID3D11RenderTargetView> view;
        Check(device->CreateRenderTargetView(target.Get(), nullptr, &view), "CreateRenderTargetView");
        context->OMSetRenderTargets(1, view.GetAddressOf(), nullptr);
        const D3D11_VIEWPORT viewport{0, 0, Width, Height, 0, 1};
        context->RSSetViewports(1, &viewport);
    }

    ComPtr<ID3D11Texture2D> Texture(unsigned width, unsigned height, DXGI_FORMAT format,
        unsigned bind, D3D11_USAGE usage, unsigned cpu, const D3D11_SUBRESOURCE_DATA* data)
    {
        D3D11_TEXTURE2D_DESC description{};
        description.Width = width;
        description.Height = height;
        description.MipLevels = 1;
        description.ArraySize = 1;
        description.Format = format;
        description.SampleDesc.Count = 1;
        description.Usage = usage;
        description.BindFlags = bind;
        description.CPUAccessFlags = cpu;
        ComPtr<ID3D11Texture2D> texture;
        Check(device->CreateTexture2D(&description, data, &texture), "CreateTexture2D");
        return texture;
    }

    void Draw(const TestImage& pixels, const Ramp& ramp, float saturation)
    {
        const D3D11_SUBRESOURCE_DATA pixelsData{pixels.data(), sizeof(Pixel) * Width, 0};
        const D3D11_SUBRESOURCE_DATA rampData{ramp.data(), sizeof(uint16_t) * Width, 0};
        auto input = Texture(Width, Height, DXGI_FORMAT_R8G8B8A8_UNORM,
            D3D11_BIND_SHADER_RESOURCE, D3D11_USAGE_IMMUTABLE, 0, &pixelsData);
        auto lut = Texture(Width, 3, DXGI_FORMAT_R16_UINT,
            D3D11_BIND_SHADER_RESOURCE, D3D11_USAGE_IMMUTABLE, 0, &rampData);
        ComPtr<ID3D11ShaderResourceView> sourceView, lutView;
        Check(device->CreateShaderResourceView(input.Get(), nullptr, &sourceView), "Create source SRV");
        Check(device->CreateShaderResourceView(lut.Get(), nullptr, &lutView), "Create LUT SRV");
        ID3D11ShaderResourceView* views[]{sourceView.Get(), lutView.Get()};
        const FloatPixel constants{saturation, 0, 0, 0};
        context->UpdateSubresource(parameters.Get(), 0, nullptr, constants.data(), 0, 0);
        context->PSSetShaderResources(0, 2, views);
        context->Draw(3, 0);
        context->CopyResource(staging.Get(), target.Get());
    }
};

TestImage Pixels()
{
    TestImage result{};
    for (unsigned i = 0; i < Width; ++i) {
        auto value = static_cast<uint8_t>(i);
        result[i] = {value, value, value, 0};
        result[i + Width] = {value, 0, 0, 19};
        result[i + 2 * Width] = {0, value, 0, 127};
        result[i + 3 * Width] = {0, 0, value, 255};
    }
    return result;
}

double Verify(Renderer& renderer, const Ramp& lut, float saturation)
{
    const auto pixels = Pixels();
    renderer.Draw(pixels, lut, saturation);
    D3D11_MAPPED_SUBRESOURCE mapped{};
    Check(renderer.context->Map(renderer.staging.Get(), 0, D3D11_MAP_READ, 0, &mapped), "Map texture");
    double maxError = 0;
    for (unsigned row = 0; row < Height; ++row) {
        const auto* actual = reinterpret_cast<const FloatPixel*>(
            static_cast<const uint8_t*>(mapped.pData) + row * mapped.RowPitch);
        for (unsigned column = 0; column < Width; ++column) {
            const auto& input = pixels[row * Width + column];
            const double luminance = 0.2126 * input[0] + 0.7152 * input[1] + 0.0722 * input[2];
            for (unsigned channel = 0; channel < 3; ++channel) {
                const double index = luminance * (1 - saturation) + input[channel] * saturation;
                const auto lower = std::min(static_cast<unsigned>(index), Width - 1);
                const auto upper = std::min(lower + 1, Width - 1);
                const double expected = (lut[channel * Width + lower] * (1 - (index - lower)) +
                    lut[channel * Width + upper] * (index - lower)) / 65535.0;
                const double value = actual[column][channel];
                maxError = std::isfinite(value) ? std::max(maxError, std::abs(value - expected)) : 1.0;
            }
            if (actual[column][3] != 1.0f)
                maxError = 1;
        }
    }
    renderer.context->Unmap(renderer.staging.Get(), 0);
    return maxError;
}
} // namespace

int main(int argc, char** argv)
{
    try {
        if (argc < 3 || argc > 4 || (argc == 4 && std::string(argv[3]) != "--hardware")) {
            std::cerr << "Usage: redlight-gpu-tests Filter.hlsl fixture-directory [--hardware]\n";
            return 2;
        }
        const bool hardware = argc == 4;
        Renderer renderer(ReadBytes(argv[1]), hardware ? D3D_DRIVER_TYPE_HARDWARE : D3D_DRIVER_TYPE_WARP);
        const std::filesystem::path directory(argv[2]);
        constexpr const char* names[]{"identity", "day", "warm", "sunset", "late", "night",
            "minimum-white-point", "pure-red", "invert", "invert-late", "extreme"};
        constexpr float saturations[]{1, 0.5f, 0};
        // One 16-bit LUT code allows for floating-point interpolation of the synthetic step.
        constexpr double tolerance = 1.0 / 65535.0;
        for (const char* name : names) {
            auto ramp = ReadRamp(directory / (std::string(name) + ".ramp"));
            for (float saturation : saturations) {
                const double error = Verify(renderer, ramp, saturation);
                std::cout << name << " saturation=" << saturation << " max-error=" << error << '\n';
                if (error > tolerance)
                    return 1;
            }
        }
        return 0;
    } catch (const std::exception& error) {
        std::cerr << error.what() << '\n';
        return 1;
    }
}
