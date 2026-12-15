namespace Yomori.Services;

/// <summary>Direct-only renderers deliberately have no ordinary DXGI back buffer.</summary>
internal static class RdpResizePolicy
{
    internal static bool IsNoOp(bool initialized, bool hasSwapChain, bool hasBackBuffer,
        uint currentWidth, uint currentHeight, uint requestedWidth, uint requestedHeight) =>
        !initialized || (currentWidth == requestedWidth && currentHeight == requestedHeight &&
            (!hasSwapChain || hasBackBuffer));
}
