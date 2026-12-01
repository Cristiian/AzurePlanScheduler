using System.Runtime.InteropServices;
using System.Windows;

namespace Scaler.Wpf.Services;

public interface IClipboardService
{
    bool TrySetText(string text);
}

public sealed class ClipboardService : IClipboardService
{
    public bool TrySetText(string text)
    {
        try
        {
            Clipboard.SetText(text);
            return true;
        }
        catch (ExternalException)
        {
            // Another program is holding the clipboard.
            return false;
        }
    }
}
