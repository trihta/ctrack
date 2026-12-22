using System.Runtime.InteropServices;

namespace Ctrack.ReceiptAgent;

/// <summary>
/// OpenCV's own limit for the pictures it decodes, behind <see cref="ImageHeader"/>. The library reads it from the
/// environment once, when it is loaded, so this must come before the first use of OpenCV.
/// </summary>
public static class OpenCvLimits
{
    private const string Name = "OPENCV_IO_MAX_IMAGE_PIXELS";

    public static void Apply()
    {
        var pixels = ImagePrep.MaxPixels.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Environment.SetEnvironmentVariable(Name, pixels);
        // On Linux .NET keeps changes to itself; native code sees only what the C library has.
        if (OperatingSystem.IsLinux()) setenv(Name, pixels, 1);
    }

    [DllImport("libc", CharSet = CharSet.Ansi)]
    private static extern int setenv(string name, string value, int overwrite);
}
