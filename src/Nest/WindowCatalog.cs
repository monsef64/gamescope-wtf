using System.Diagnostics;
using System.Text;
using Nest.Interop;

namespace Nest;

internal sealed record WindowEntry(IntPtr Handle, string Title, string ProcessName, uint ProcessId, int Width, int Height);

internal static class WindowCatalog
{
    internal static IReadOnlyList<WindowEntry> GetVisibleWindows()
    {
        var windows = new List<WindowEntry>(32);
        var ownProcessId = (uint)Environment.ProcessId;

        NativeMethods.EnumWindows((window, _) =>
        {
            if (windows.Count >= 160 || !NativeMethods.IsWindowVisible(window) || NativeMethods.IsIconic(window))
            {
                return windows.Count < 160;
            }

            // Owned windows are generally transient dialogs or tooltips, not app surfaces.
            if (NativeMethods.GetWindow(window, NativeMethods.GwOwner) != IntPtr.Zero)
            {
                return true;
            }

            var titleLength = NativeMethods.GetWindowTextLength(window);
            if (titleLength <= 0)
            {
                return true;
            }

            var titleBuffer = new StringBuilder(Math.Min(titleLength + 1, 1024));
            var copied = NativeMethods.GetWindowText(window, titleBuffer, titleBuffer.Capacity);
            var title = titleBuffer.ToString().Trim();
            if (copied <= 0 || string.IsNullOrWhiteSpace(title))
            {
                return true;
            }

            NativeMethods.GetWindowThreadProcessId(window, out var processId);
            if (processId == 0 || processId == ownProcessId)
            {
                return true;
            }

            if (!NativeMethods.GetWindowRect(window, out var bounds) || bounds.Width < 160 || bounds.Height < 100)
            {
                return true;
            }

            var processName = "Application";
            try
            {
                using var process = Process.GetProcessById((int)processId);
                processName = process.ProcessName;
            }
            catch (ArgumentException)
            {
                // The process may have exited between enumeration and lookup.
            }
            catch (InvalidOperationException)
            {
                // The process may have exited between enumeration and lookup.
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // Some protected processes do not expose process metadata.
            }

            windows.Add(new WindowEntry(window, title, processName, processId, bounds.Width, bounds.Height));
            return true;
        }, IntPtr.Zero);

        return windows
            .OrderBy(item => item.ProcessName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }
}
