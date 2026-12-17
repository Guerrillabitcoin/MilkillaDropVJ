using System.Runtime.InteropServices;

namespace MilkillaDropVJ.Services;

/// <summary>
/// t87 (cuelgue deck 1): llamadas a ventanas de OTRO proceso (los decks visualizador) que no
/// pueden bloquear al panel. SetWindowText / SetWindowPos / PrintWindow esperan a que el deck
/// procese el mensaje; si el deck está compilando shaders o colgado, el hilo de UI se queda
/// esperando con él. Aquí todo va con timeout o en asíncrono.
/// </summary>
public static class WindowSafe
{
    private const uint WM_NULL = 0x0000;
    private const uint WM_SETTEXT = 0x000C;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsHungAppWindow(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeoutMs, out IntPtr result);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeoutText(IntPtr hWnd, uint msg, IntPtr wParam, string lParam,
        uint flags, uint timeoutMs, out IntPtr result);

    /// <summary>
    /// true si la ventana contesta a WM_NULL en <paramref name="timeoutMs"/> ms.
    /// Bloquea como mucho ese tiempo: desde la UI usar timeouts cortos o llamarlo en Task.Run.
    /// </summary>
    public static bool IsResponsive(IntPtr hwnd, uint timeoutMs = 50)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            if (!IsWindow(hwnd)) return false;
            if (IsHungAppWindow(hwnd)) return false;
            return SendMessageTimeout(hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG, timeoutMs, out _) != IntPtr.Zero;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Cambia el título sin quedarse esperando a un deck ocupado (SetWindowText sí esperaría).</summary>
    public static bool TrySetText(IntPtr hwnd, string text, uint timeoutMs = 100)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            return SendMessageTimeoutText(hwnd, WM_SETTEXT, IntPtr.Zero, text, SMTO_ABORTIFHUNG, timeoutMs, out _) != IntPtr.Zero;
        }
        catch
        {
            return false;
        }
    }
}
