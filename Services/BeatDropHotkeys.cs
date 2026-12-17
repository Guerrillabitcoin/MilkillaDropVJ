using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MilkillaDropVJ.Services;

/// <summary>
/// Controles útiles hacia BeatDrop que SÍ existen (teclas), no rates en vivo.
/// Envía por PostMessage al hwnd del deck sin SetForegroundWindow (no roba foco).
/// </summary>
public static class BeatDropHotkeys
{
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_KEYUP = 0x0101;
    private const int VK_SPACE = 0x20;
    private const int VK_BACK = 0x08;
    private const int VK_H = 0x48;
    private const int VK_SCROLL = 0x91;

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    public sealed record KeyResult(bool Ok, string Message);

    public static KeyResult NextPresetSoft() => SendVirtualKey(VK_SPACE, "Space (siguiente preset)");
    public static KeyResult NextPresetHard() => SendVirtualKey(VK_H, "H (hard cut)");
    public static KeyResult PrevPreset() => SendVirtualKey(VK_BACK, "Backspace (preset anterior)");

    public static KeyResult TogglePresetLock() =>
        SendVirtualKey(VK_SCROLL, "Scroll Lock (bloquear/desbloquear cambio automático de preset)");

    public const int VK_F4 = 0x73;

    /// <summary>Envía una tecla (down/up) a una ventana concreta del visualizador, sin robar el foco.</summary>
    public static bool PostKeyTo(IntPtr hwnd, int vk)
    {
        if (hwnd == IntPtr.Zero) return false;
        var ok1 = PostMessage(hwnd, WM_KEYDOWN, (IntPtr)vk, IntPtr.Zero);
        var ok2 = PostMessage(hwnd, WM_KEYUP, (IntPtr)vk, IntPtr.Zero);
        return ok1 && ok2;
    }

    /// <summary>Envía tecla al hwnd indicado (deck concreto) o al primero encontrado.</summary>
    public static KeyResult SendVirtualKeyTo(IntPtr hwnd, int vk, string label)
    {
        if (hwnd == IntPtr.Zero)
            hwnd = BeatDropLoader.FindBeatDropHwnd();
        if (hwnd == IntPtr.Zero)
            return new KeyResult(false, "Visualizador no encontrado (abre Milkilla-Suite.bat).");

        var ok1 = PostMessage(hwnd, WM_KEYDOWN, (IntPtr)vk, IntPtr.Zero);
        var ok2 = PostMessage(hwnd, WM_KEYUP, (IntPtr)vk, IntPtr.Zero);
        if (!ok1 && !ok2)
            return new KeyResult(false, "No se pudo enviar " + label + " al visualizador.");
        return new KeyResult(true, "Enviado al visualizador: " + label);
    }

    private static KeyResult SendVirtualKey(int vk, string label) =>
        SendVirtualKeyTo(IntPtr.Zero, vk, label);

    public static bool IsBeatDropRunning()
    {
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (DualDeckService.IsBeatDropProcessName(p.ProcessName))
                        return true;
                }
                catch { /* ignore */ }
            }
            return BeatDropLoader.FindBeatDropHwnd() != IntPtr.Zero;
        }
        catch { return false; }
    }
}
