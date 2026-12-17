# Hard-link helpers shared by New-InstanceWebRoot.ps1 and Test-InstanceWebRoot.ps1. Dot-source it.
# The link count comes from GetFileInformationByHandle and throws when it cannot be read, so a safety
# check fails closed. (fsutil hardlink list prints an error line under some filter drivers, which a
# line count reads as "1 link".)
if (-not ('D365Fo.FileLinks' -as [type])) {
    Add-Type -TypeDefinition @'
using System; using System.IO; using System.Runtime.InteropServices; using Microsoft.Win32.SafeHandles;
namespace D365Fo { public static class FileLinks {
  [StructLayout(LayoutKind.Sequential)] struct Info {
    // FILETIME is two DWORDs (4-byte aligned); a long here would add padding and shift Links.
    public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh; public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
  [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
  static extern bool CreateHardLinkW(string newFile, string existingFile, IntPtr sa);
  [DllImport("kernel32.dll", SetLastError = true)]
  static extern bool GetFileInformationByHandle(SafeFileHandle h, out Info info);
  static string Long(string p) { return p.StartsWith(@"\\?\") ? p : @"\\?\" + Path.GetFullPath(p); }
  public static void Create(string newFile, string existingFile) {
    if (!CreateHardLinkW(Long(newFile), Long(existingFile), IntPtr.Zero))
      throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "CreateHardLink " + newFile);
  }
  public static uint Count(string file) {
    using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
      Info info;
      if (!GetFileInformationByHandle(fs.SafeFileHandle, out info))
        throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "GetFileInformationByHandle " + file);
      return info.Links;
    }
  }
} }
'@
}
