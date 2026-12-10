using System.Runtime.InteropServices;
using Silk.NET.GLFW;

namespace Meitou.Game.Host;

/// <summary>
/// GLFW's UTF-8 system clipboard. Silk's keyboard binding marshals it as ANSI on Windows.
/// </summary>
static unsafe class ClipboardText
{
    /// <summary>
    /// The system clipboard's text, or null when it has no text or the platform cannot open it.
    /// </summary>
    public static string? Read()
    {
        var read = (delegate* unmanaged[Cdecl]<WindowHandle*, nint>)GlfwProvider.GLFW.Value.Context.GetProcAddress("glfwGetClipboardString");
        try
        {
            return Marshal.PtrToStringUTF8(read(null));
        }
        catch (GlfwException ex) when (ex.ErrorCode is ErrorCode.FormatUnavailable or ErrorCode.PlatformError)
        {
            return null;
        }
    }

    /// <summary>
    /// Copies text to the system clipboard. GLFW copies the UTF-8 bytes before returning.
    /// </summary>
    public static void Write(string text)
    {
        var write = (delegate* unmanaged[Cdecl]<WindowHandle*, nint, void>)GlfwProvider.GLFW.Value.Context.GetProcAddress("glfwSetClipboardString");
        nint utf8 = Marshal.StringToCoTaskMemUTF8(text);
        try
        {
            write(null, utf8);
        }
        finally
        {
            Marshal.FreeCoTaskMem(utf8);
        }
    }
}
