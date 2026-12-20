using System;
using System.IO;
using Microsoft.Win32;

namespace Phonemic.Server;

/// <summary>Per-user DirectShow registration for the Phonemic virtual camera.</summary>
public static class VirtualCameraRegistry
{
    public const string FriendlyName = "Phonemic Virtual Camera";
    public const string FilterClsid = "{7C5D2A90-2D7E-4B44-9E8A-5F4B6C3D2A10}";
    public const string PropertiesClsid = "{7C5D2A90-2D7E-4B44-9E8A-5F4B6C3D2A11}";
    public const string VideoInputCategory = "{860BB310-5D01-11D0-BD3B-00A0C911CE86}";

    private const string Classes = @"Software\Classes";
    private const string ClsidRoot = Classes + @"\CLSID";
    private static string InstanceRoot => ClsidRoot + "\\" + VideoInputCategory + @"\Instance";

    public static string DllPath => Path.Combine(AppContext.BaseDirectory, "PhonemicFilter64.dll");

    public static bool IsRegistered()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(FilterKey(FilterClsid) + @"\InprocServer32");
            if (key?.GetValue("") is not string path)
                return false;
            return string.Equals(Path.GetFullPath(path), Path.GetFullPath(DllPath), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static void Register()
    {
        var dll = Path.GetFullPath(DllPath);
        if (!File.Exists(dll))
            throw new FileNotFoundException("Virtual camera filter not found. Run native\\build.ps1 before publishing.", dll);

        foreach (var (clsid, description) in new[]
                 {
                     (FilterClsid, FriendlyName),
                     (PropertiesClsid, FriendlyName + " Configuration"),
                 })
        {
            Set(FilterKey(clsid), null, description);
            Set(FilterKey(clsid) + @"\InprocServer32", null, dll);
            Set(FilterKey(clsid) + @"\InprocServer32", "ThreadingModel", "Both");
        }

        var instance = InstanceRoot + "\\" + FilterClsid;
        Set(instance, null, FriendlyName);
        Set(instance, "CLSID", FilterClsid);
        Set(instance, "FriendlyName", FriendlyName);
        Set(instance, "DevicePath", "phonemic:0");
    }

    public static void Unregister()
    {
        Delete(InstanceRoot + "\\" + FilterClsid);
        Delete(FilterKey(FilterClsid));
        Delete(FilterKey(PropertiesClsid));
    }

    private static string FilterKey(string clsid) => ClsidRoot + "\\" + clsid;

    private static void Set(string path, string? name, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(path);
        key.SetValue(name ?? "", value, RegistryValueKind.String);
    }

    private static void Delete(string path)
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
        }
        catch
        {
            // A stale or protected registration must not prevent the mic server stopping.
        }
    }
}
