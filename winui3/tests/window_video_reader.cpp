// Diagnostic reader for WindowInputProbe motion only. Start before pipe_open;
// supply its PID, then send the handshake via stdin, never via the command line.
#include "../tools/frame-sdk/window_pipe.hpp"
#include <iostream>

static int decode(const BYTE* row) {
    int code = 0;
    for (int bit = 0; bit < 20; ++bit) {
        const BYTE* p = row + 4 * (6 + 12 * bit);
        if (p[0] > 224 && p[1] > 224 && p[2] > 224) code |= 1 << bit;
        else if (p[0] > 32 || p[1] > 32 || p[2] > 32) return -1;
    }
    return (code >> 16) == 10 ? code & 65535 : -1;
}

int main(int argc, char** argv) try {
    if (argc == 2 && std::string_view(argv[1]) == "--self-test") {
        BYTE row[240 * 4]{};
        if (decode(row) != -1) return 1;
        for (int i = 0; i < 20; ++i)
            if (0xA1234 & (1 << i)) std::memset(row + i * 48, 255, 48);
        return decode(row) == 0x1234 ? 0 : 1;
    }
    std::string name, proof, mode;
    DWORD pid{};
    uint64_t started{};
    int64_t luid{};
    UINT width{}, height{};
    if (!(std::cin >> name >> pid >> started >> proof >> luid >> width >> height >> mode) ||
        width != 1920 || height != 1080 || (mode != "continuous" && mode != "step")) return 2;
    yomori::window_pipe pipe(name, pid, started, proof, luid, width, height);
    SecureZeroMemory(proof.data(), proof.size());
    Microsoft::WRL::ComPtr<ID3D11Texture2D> staging;
    LARGE_INTEGER frequency{};
    if (!QueryPerformanceFrequency(&frequency)) return 3;
    char command{};
    while (mode == "continuous" || (std::cin >> command && command == 'r')) {
        int marker = -1;
        auto frame = pipe.read([&](ID3D11Device1* d, ID3D11DeviceContext* c, ID3D11Texture2D* t) {
            if (!staging) {
                D3D11_TEXTURE2D_DESC desc{};
                desc.Width = 240; desc.Height = desc.ArraySize = desc.MipLevels = desc.SampleDesc.Count = 1;
                desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
                desc.Usage = D3D11_USAGE_STAGING; desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
                if (FAILED(d->CreateTexture2D(&desc, nullptr, &staging))) throw std::runtime_error("staging");
            }
            const D3D11_BOX box{64,70,0,304,71,1};
            c->CopySubresourceRegion(staging.Get(), 0, 0, 0, 0, t, 0, &box);
            D3D11_MAPPED_SUBRESOURCE data{};
            if (FAILED(c->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &data))) throw std::runtime_error("map");
            marker = decode(static_cast<const BYTE*>(data.pData));
            c->Unmap(staging.Get(), 0);
        });
        LARGE_INTEGER qpc{};
        if (!QueryPerformanceCounter(&qpc)) return 3;
        auto ack = qpc.QuadPart / frequency.QuadPart * 10000000LL +
            (qpc.QuadPart % frequency.QuadPart) * 10000000LL / frequency.QuadPart;
        std::cout << frame.sequence << ',' << ack << ',' << marker << std::endl;
        if (!std::cout || marker < 0) return 4;
    }
    return 0;
} catch (const std::exception& e) {
    std::cerr << e.what() << std::endl;
    return 1;
}
