using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;

namespace CopyFixPaste.Tests;

/// <summary>
/// TaskDialog (the first-start, install and uninstall questions) needs Common Controls 6, which only the app's manifest
/// can ask for. Without it TaskDialog throws, which once ended start-up before the tray icon existed. A TaskDialog can't
/// be shown here: testhost.exe has no such manifest, so the manifest itself is checked.
/// </summary>
public class AppManifestTests
{
    private static readonly XNamespace Asm = "urn:schemas-microsoft-com:asm.v1";

    private static void AssertRequestsCommonControls6(XDocument manifest)
    {
        var identity = manifest.Descendants(Asm + "dependentAssembly").Elements(Asm + "assemblyIdentity")
            .SingleOrDefault(e => (string?)e.Attribute("name") == "Microsoft.Windows.Common-Controls");
        Assert.NotNull(identity);
        Assert.Equal("6.0.0.0", (string?)identity.Attribute("version"));
        Assert.Equal("6595b64144ccf1df", (string?)identity.Attribute("publicKeyToken"));
        Assert.Equal("win32", (string?)identity.Attribute("type"));
    }

    [Fact]
    public void The_manifest_asks_for_Common_Controls_6()
    {
        AssertRequestsCommonControls6(XDocument.Load(Path.Combine(TestPaths.SourceFolder(), "app.manifest")));
    }

    [Fact]
    public void The_project_uses_the_manifest()
    {
        var project = XDocument.Load(Path.Combine(TestPaths.SourceFolder(), "CopyFixPaste.csproj"));

        Assert.Contains(project.Descendants("ApplicationManifest"), e => e.Value.Trim() == "app.manifest");
    }

    [Fact]
    public void The_built_exe_carries_the_manifest()
    {
        var exe = Path.Combine(AppContext.BaseDirectory, "CopyFixPaste.exe");
        if (!File.Exists(exe)) return; // no apphost next to the tests: the source checks above still hold

        var manifest = ReadManifestResource(exe);

        Assert.NotNull(manifest);
        AssertRequestsCommonControls6(XDocument.Parse(manifest));
    }

    // ---------------- RT_MANIFEST ----------------

    private const uint LoadLibraryAsDatafile = 0x00000002;
    private const int RtManifest = 24;
    private const int CreateProcessManifestId = 1;

    /// <summary>The exe's own manifest resource (RT_MANIFEST, ID 1), read without running it.</summary>
    private static string? ReadManifestResource(string exe)
    {
        var module = LoadLibraryEx(exe, IntPtr.Zero, LoadLibraryAsDatafile);
        if (module == IntPtr.Zero) return null;
        try
        {
            var info = FindResource(module, CreateProcessManifestId, RtManifest);
            if (info == IntPtr.Zero) return null;
            var data = LoadResource(module, info);
            var size = SizeofResource(module, info);
            var pointer = LockResource(data);
            if (pointer == IntPtr.Zero || size == 0) return null;
            var bytes = new byte[size];
            Marshal.Copy(pointer, bytes, 0, (int)size);
            return Encoding.UTF8.GetString(bytes).TrimStart('﻿').TrimEnd('\0');
        }
        finally
        {
            FreeLibrary(module);
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryEx(string fileName, IntPtr file, uint flags);

    [DllImport("kernel32.dll", EntryPoint = "FindResourceW")]
    private static extern IntPtr FindResource(IntPtr module, nint name, nint type);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LoadResource(IntPtr module, IntPtr info);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LockResource(IntPtr data);

    [DllImport("kernel32.dll")]
    private static extern uint SizeofResource(IntPtr module, IntPtr info);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(IntPtr module);
}
