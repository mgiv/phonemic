using System;
using System.Runtime.InteropServices;

namespace Phonemic.Tray;

/// <summary>
/// The Windows attention chime, so a phone that cannot come back is audible even
/// when the window is hidden in the tray.
/// </summary>
public static class AlertSound
{
    private const uint SndAlias = 0x00010000;
    private const uint SndAsync = 0x0001;

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern bool PlaySoundW(string? sound, IntPtr module, uint flags);

    public static void Play()
    {
        try
        {
            PlaySoundW("SystemExclamation", IntPtr.Zero, SndAlias | SndAsync);
        }
        catch
        {
            // No audio device or no system sound scheme: nothing to do.
        }
    }
}
