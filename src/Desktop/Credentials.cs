using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;

namespace DK.Vm.Desktop;

internal static class Credentials
{
    static string FileFor(string id) => Data.IsId(id)
        ? LocalPath.Below(Data.AppRoot, $@"Credentials\{id}.json")
        : throw new VmException("INVALID_PROFILE");

    internal static string Save(string guestUser, SecureString guestPassword, SecureString? vmPassword)
    {
        if (string.IsNullOrWhiteSpace(guestUser) || guestUser.Any(char.IsControl) ||
            guestPassword.Length == 0 || vmPassword is { Length: 0 })
            throw new VmException("AUTH_REQUIRED");
        string id = Guid.NewGuid().ToString("N");
        var bytes = Encoding.Unicode.GetBytes(guestUser);
        try
        {
            Disk.Write(FileFor(id), new
            {
                user = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser),
                guest = Protect(guestPassword),
                vm = vmPassword == null ? null : Protect(vmPassword)
            });
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        return id;
    }

    static byte[] Protect(SecureString value)
    {
        var bytes = new byte[checked(value.Length * 2)];
        nint memory = Marshal.SecureStringToGlobalAllocUnicode(value);
        try
        {
            Marshal.Copy(memory, bytes, 0, bytes.Length);
            return ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
        }
        finally
        {
            Marshal.ZeroFreeGlobalAllocUnicode(memory);
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    internal static void Discard(string id) => File.Delete(FileFor(id));
}
