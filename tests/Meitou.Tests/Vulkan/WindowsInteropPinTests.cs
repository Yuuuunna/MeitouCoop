using System.Runtime.InteropServices;
using Meitou.Game.Rendering.Gpu;

namespace Meitou.Tests.Vulkan;

/// <summary>
/// Verifies that pinning Windows DirectX interop modules keeps loaded modules mapped without loading absent ones.
/// </summary>
public partial class WindowsInteropPinTests
{
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string moduleName);

    /// <summary>
    /// Already-loaded <c>d3d12.dll</c> must stay mapped at its original base address after <c>FreeLibrary</c>, while absent interop DLLs stay unloaded.
    /// </summary>
    [Fact]
    public void PinWindowsInteropModules_pins_only_loaded_modules_and_prevents_unload()
    {
        if (!OperatingSystem.IsWindows()) return;

        bool d3d11WasLoaded = GetModuleHandleW("d3d11.dll") != 0;
        bool d3d12WasLoaded = GetModuleHandleW("d3d12.dll") != 0;

        VulkanPresenter.PinWindowsInteropModules();
        if (!d3d12WasLoaded) Assert.Equal(0, GetModuleHandleW("d3d12.dll"));
        if (!d3d11WasLoaded) Assert.Equal(0, GetModuleHandleW("d3d11.dll"));

        nint loaded = NativeLibrary.Load("d3d12.dll");
        Assert.NotEqual(0, loaded);

        VulkanPresenter.PinWindowsInteropModules();
        NativeLibrary.Free(loaded);

        Assert.Equal(loaded, GetModuleHandleW("d3d12.dll"));
        if (!d3d11WasLoaded) Assert.Equal(0, GetModuleHandleW("d3d11.dll"));
    }
}