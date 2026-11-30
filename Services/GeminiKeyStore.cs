using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace DynamicIslandWin.Services;

internal sealed class GeminiKeyStore(string target, string legacyPath)
{
    private const int Generic = 1;
    private const int PersistLocalMachine = 2;
    private const int NotFound = 1168;
    private static readonly GeminiKeyStore Store = new("Outside Company/OC Dynamic Island/Gemini API",
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DynamicIslandWin", "gemini.key"));

    internal static void Save(string key) => Store.WriteSavedKey(key);
    internal static bool HasSavedKey => Store.ReadSavedKey() != null;
    internal static string Read() => Store.ReadSavedKey() ?? Environment.GetEnvironmentVariable("GEMINI_API_KEY")?.Trim() ?? "";

    internal string? ReadSavedKey()
    {
        try
        {
            if (CredRead(target, Generic, 0, out var pointer))
            {
                try
                {
                    var credential = Marshal.PtrToStructure<Credential>(pointer);
                    return Marshal.PtrToStringUni(credential.Blob, credential.BlobSize / sizeof(char));
                }
                finally { CredFree(pointer); }
            }
            int error = Marshal.GetLastWin32Error();
            if (error != NotFound) throw new Win32Exception(error);
            if (File.Exists(legacyPath))
            {
                byte[] plaintext = ProtectedData.Unprotect(File.ReadAllBytes(legacyPath), null, DataProtectionScope.CurrentUser);
                try
                {
                    string key = Encoding.UTF8.GetString(plaintext).Trim();
                    if (key.Length == 0) return null;
                    try { WriteSavedKey(key); }
                    catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
                    {
                        // Keep the usable legacy key if Windows cannot finish the migration.
                        AppLog.Error("Migrate Gemini key", ex);
                    }
                    return key;
                }
                finally { CryptographicOperations.ZeroMemory(plaintext); }
            }
        }
        catch (Exception ex) when (ex is Win32Exception or CryptographicException or IOException or UnauthorizedAccessException)
        {
            AppLog.Error("Read Gemini key", ex);
        }
        return null;
    }

    internal void WriteSavedKey(string key)
    {
        key = key.Trim();
        if (key.Length == 0)
        {
            // Remove the old file first so a successfully deleted credential cannot be restored from it.
            DeleteLegacyFile();
            if (!CredDelete(target, Generic, 0))
            {
                int error = Marshal.GetLastWin32Error();
                if (error != NotFound) throw new Win32Exception(error);
            }
            return;
        }

        const int maxBlobBytes = 2560;
        if (key.Length > maxBlobBytes / sizeof(char) || key.Any(char.IsControl))
            throw new ArgumentException("Invalid Gemini API key.");
        var pointer = Marshal.StringToCoTaskMemUni(key);
        try
        {
            var credential = new Credential
            {
                Type = Generic, Target = target, Blob = pointer, BlobSize = key.Length * sizeof(char),
                Persist = PersistLocalMachine, UserName = "Gemini API"
            };
            if (!CredWrite(ref credential, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { Marshal.ZeroFreeCoTaskMemUnicode(pointer); }
        try { DeleteLegacyFile(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppLog.Error("Remove old Gemini key file", ex); }
    }

    private void DeleteLegacyFile()
    {
        try { File.Delete(legacyPath); }
        catch (DirectoryNotFoundException) { }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public int Flags, Type;
        public string Target;
        public IntPtr Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public int BlobSize;
        public IntPtr Blob;
        public int Persist, AttributeCount;
        public IntPtr Attributes, TargetAlias;
        public string UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref Credential credential, int flags);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, int type, int flags);
    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr credential);
}
