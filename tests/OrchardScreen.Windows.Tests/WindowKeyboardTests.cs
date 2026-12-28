using System.Runtime.InteropServices;
using OrchardScreen.Client;
using OrchardScreen.Desktop.Input;
using OrchardScreen.Windows.Input;

namespace OrchardScreen.Windows.Tests;

public class WindowKeyboardTests
{
    [Fact]
    public void ClickReclaimsKeyboardIfFocusReturnedBeforeTheWindowWasForeground()
    {
        // A message-only window can never install a foreground keyboard hook.
        nint hwnd = CreateWindowExW(0, "STATIC", null, 0, 0, 0, 0, 0, -3, 0, 0, 0);
        Assert.NotEqual(0, hwnd);
        try
        {
            using var keyboard = new WindowKeyboard(hwnd, (_, _) => Assert.Fail("Unexpected input"), _ => { }, () => { });
            Assert.False(keyboard.IsForeground);
            keyboard.Focus(true);

            // The next pointer press sees the foreground window, but XAML focus hasn't changed again.
            var pointer = new PointerState();
            var action = pointer.Route(PointerChange.Pressed, 1, PointerButtons.Left, inside: true, foreground: true,
                inControl: keyboard.InControl(viewFocused: true, released: false));
            Assert.Equal(PointerAction.Focus, action);
        }
        finally { DestroyWindow(hwnd); }
    }

    [Theory]
    [InlineData(0xa0, 0x2a, 0x00, PhysicalKeys.LShift)]
    [InlineData(0xa1, 0x36, 0x01, PhysicalKeys.RShift)] // Windows flags Right Shift as extended.
    [InlineData(0xa1, 0x36, 0x81, PhysicalKeys.RShift)]
    [InlineData(0xa2, 0x1d, 0x00, PhysicalKeys.LCtrl)]
    [InlineData(0xa3, 0x1d, 0x01, PhysicalKeys.RCtrl)]
    [InlineData(0xa5, 0x38, 0x21, PhysicalKeys.RAlt)]
    [InlineData(0x13, 0x45, 0x00, 0x145)] // Pause
    [InlineData(0x90, 0x45, 0x01, 0x45)] // NumLock
    public void HookEventsMapToPhysicalKeysSentToTheMac(uint virtualKey, uint scan, uint flags, int expected)
    {
        int code = WindowKeyboard.PhysicalCode(virtualKey, scan, flags);
        Assert.Equal(expected, code);
        Assert.Equal(KeyDestination.Remote, new WindowsKeyRouting().Route(code, (flags & 0x80) == 0,
            altDown: false, captureSystemKeys: true));
    }

    [DllImport("user32", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint exStyle, string cls, string? name, uint style, int x, int y, int w, int h,
        nint parent, nint menu, nint instance, nint param);
    [DllImport("user32")] private static extern bool DestroyWindow(nint hwnd);
}
