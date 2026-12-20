using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Security.Cryptography;

namespace Balancer;

// Only ordinary, single-stream files and directories on a volume with stable file identifiers.
static class WindowsFiles
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoNative info);
    [StructLayout(LayoutKind.Sequential)]
    struct FileInfoNative
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WriteLow, WriteHigh, Serial, SizeHigh, SizeLow, Links, High, Low;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StreamData { public long Size; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)] public string Name; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr FindFirstStreamW(string path, int level, out StreamData data, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool FindNextStreamW(IntPtr h, out StreamData data);
    [DllImport("kernel32.dll")] static extern bool FindClose(IntPtr h);
    public static string Identity(string path)
    {
        using var handle = CreateFileW(path, 128, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info)) throw new Win32Exception();
        var attr = (FileAttributes)info.Attributes;
        if ((attr & (FileAttributes.ReparsePoint | FileAttributes.Encrypted | FileAttributes.Offline)) != 0 ||
            (!attr.HasFlag(FileAttributes.Directory) && info.Links != 1) || (info.High | info.Low) == 0) throw new InvalidDataException();
        return $"{info.Serial:X8}{info.High:X8}{info.Low:X8}{info.CreatedHigh:X8}{info.CreatedLow:X8}";
    }
    static void CheckStreams(FileSystemInfo item)
    {
        var handle = FindFirstStreamW(item.FullName, 0, out var data, 0);
        if (handle == new IntPtr(-1))
        {
            if (item is DirectoryInfo && Marshal.GetLastWin32Error() == 38) return;
            throw new Win32Exception();
        }
        try
        {
            if (data.Name != "::$DATA" || FindNextStreamW(handle, out _) || Marshal.GetLastWin32Error() != 38) throw new InvalidDataException("Unexpected file stream");
        }
        finally { FindClose(handle); }
    }
    public static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
    public static string Vault(string root)
    {
        var path = Path.Combine(root, ".anf-balancer");
        _ = Identity(path);
        var security = new DirectoryInfo(path).GetAccessControl();
        var permitted = new HashSet<string> { WindowsIdentity.GetCurrent().User!.Value, "S-1-5-18", "S-1-5-32-544" };
        if (!security.AreAccessRulesProtected || !permitted.Contains(security.GetOwner(typeof(SecurityIdentifier))!.Value)) throw new UnauthorizedAccessException();
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && !permitted.Contains(rule.IdentityReference.Value))
                throw new UnauthorizedAccessException("Private directory required");
        return path;
    }
    public sealed class Proof : IDisposable
    {
        readonly List<FileStream> handles = [];
        public string Digest { get; private set; } = "";
        public long Bytes { get; private set; }
        public static Proof Open(string path, CancellationToken ct)
        {
            var proof = new Proof();
            try
            {
                var entries = new List<Entry>();
                void Visit(FileSystemInfo item)
                {
                    ct.ThrowIfCancellationRequested();
                    _ = Identity(item.FullName);
                    CheckStreams(item);
                    var sddl = (item is DirectoryInfo d ? (FileSystemSecurity)d.GetAccessControl(AccessControlSections.All) :
                        ((FileInfo)item).GetAccessControl(AccessControlSections.All)).GetSecurityDescriptorSddlForm(AccessControlSections.All);
                    if (sddl.Length == 0) throw new InvalidDataException();
                    string relative = Path.GetRelativePath(path, item.FullName);
                    if (item is DirectoryInfo dir)
                    {
                        entries.Add(new(relative, true, 0, "", sddl));
                        foreach (var child in dir.EnumerateFileSystemInfos()) Visit(child);
                    }
                    else
                    {
                        var file = new FileStream(item.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                        proof.handles.Add(file);
                        proof.Bytes += file.Length;
                        var digest = SHA256.HashDataAsync(file, ct).AsTask().GetAwaiter().GetResult();
                        entries.Add(new(relative, false, file.Length, Convert.ToHexString(digest), sddl));
                    }
                }
                Visit(new DirectoryInfo(path));
                if (entries.Count(e => !e.Directory && Path.GetExtension(e.Relative).ToLowerInvariant() is ".vhd" or ".vhdx") != 1)
                    throw new InvalidDataException("Single container required");
                proof.Digest = ActionPlan.Hash(entries.OrderBy(e => e.Relative, StringComparer.Ordinal).ToArray());
                return proof;
            }
            catch { proof.Dispose(); throw; }
        }
        public void Dispose() { foreach (var file in handles) file.Dispose(); }
    }
    [DllImport("advapi32.dll", CharSet=CharSet.Unicode, SetLastError=true, ExactSpelling=true)]
    static extern bool SetFileSecurityW(string path, uint parts, byte[] descriptor);

    public static async Task Copy(string source, string stage, int mib, CancellationToken ct)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "robocopy.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var a in new[] { source, stage, "/E", "/COPY:DAT", "/DCOPY:DAT", "/XJ", "/SL", "/R:0", "/W:0", "/NFL", "/NDL", "/NJH", "/NJS", "/NP", "/IORATE:" + mib + "M" })
            start.ArgumentList.Add(a);
        using var proc = Process.Start(start) ?? throw new InvalidOperationException();
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        try { await proc.WaitForExitAsync(ct); }
        catch { if (!proc.HasExited) proc.Kill(true); await proc.WaitForExitAsync(CancellationToken.None); throw; }
        await Task.WhenAll(stdout,stderr);
        if (proc.ExitCode is not (0 or 1))
        {
            // Only log numeric error codes. Robocopy can include user paths.
            var code = System.Text.RegularExpressions.Regex.Match(stdout.Result+stderr.Result,@"0x[0-9a-fA-F]{8}").Value;
            throw new IOException($"Balance copy incomplete (robocopy {proc.ExitCode} {code})");
        }
        // Apply the remote security descriptor explicitly. Robocopy /COPYALL
        // preflights local privileges even for an SMB-to-SMB transfer.
        void Restore(FileSystemInfo src,FileSystemInfo dst)
        {
            ct.ThrowIfCancellationRequested();
            _=Identity(src.FullName);
            _=Identity(dst.FullName);
            static FileSystemSecurity Read(FileSystemInfo item) => item is DirectoryInfo dir
                ? dir.GetAccessControl(AccessControlSections.All) : ((FileInfo)item).GetAccessControl(AccessControlSections.All);
            var expected=Read(src);
            var actual=Read(dst);
            // Restore the original inherited ACEs directly. SetNamedSecurityInfo
            // can otherwise recompute inheritance from the private staging parent.
            uint changed=0;
            foreach(var (part,bit) in new[]{(AccessControlSections.Owner,1u),(AccessControlSections.Group,2u),
                (AccessControlSections.Access,4u),(AccessControlSections.Audit,8u)})
                if(expected.GetSecurityDescriptorSddlForm(part)!=actual.GetSecurityDescriptorSddlForm(part)) changed|=bit;
            if(changed!=0 && !SetFileSecurityW(dst.FullName,changed,expected.GetSecurityDescriptorBinaryForm()))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var restored=Read(dst);
            foreach(var part in new[]{AccessControlSections.Owner,AccessControlSections.Group,AccessControlSections.Access,AccessControlSections.Audit,AccessControlSections.All})
                if(restored.GetSecurityDescriptorSddlForm(part)!=expected.GetSecurityDescriptorSddlForm(part))
                    throw new IOException($"Balance security readback mismatch ({part}, directory={src is DirectoryInfo})");
            if(src is DirectoryInfo parent)
                foreach(var child in parent.EnumerateFileSystemInfos())
                {
                    var path=Path.Combine(dst.FullName,child.Name);
                    Restore(child,child is DirectoryInfo ? new DirectoryInfo(path) : new FileInfo(path));
                }
        }
        Restore(new DirectoryInfo(source),new DirectoryInfo(stage));
    }
    public static void RemoveOwned(string path, string identity)
    {
        if (!Exists(path)) return;
        if (identity == "" || Identity(path) != identity) throw new InvalidDataException("Folder identity changed");
        void Remove(DirectoryInfo dir)
        {
            _ = Identity(dir.FullName);
            foreach (var child in dir.EnumerateFileSystemInfos())
            {
                _ = Identity(child.FullName);
                if (child is DirectoryInfo sub) Remove(sub); else child.Delete();
            }
            dir.Delete(false);
        }
        Remove(new DirectoryInfo(path));
    }
}
