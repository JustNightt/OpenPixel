using System;
using System.Runtime.InteropServices;
using System.Text;

namespace OpenPixel.Services
{
    // Small wrapper over the Windows Credential Manager. API keys never enter
    // config.json, logs, or the renderer; they live under the signed-in user.
    public static class CredentialStore
    {
        private const uint CRED_TYPE_GENERIC = 1;
        private const uint CRED_PERSIST_LOCAL_MACHINE = 2;
        private const int CRED_MAX_CREDENTIAL_BLOB_SIZE = 5 * 512;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct CREDENTIAL
        {
            public uint Flags;
            public uint Type;
            [MarshalAs(UnmanagedType.LPWStr)] public string TargetName;
            [MarshalAs(UnmanagedType.LPWStr)] public string Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public uint CredentialBlobSize;
            public IntPtr CredentialBlob;
            public uint Persist;
            public uint AttributeCount;
            public IntPtr Attributes;
            [MarshalAs(UnmanagedType.LPWStr)] public string TargetAlias;
            [MarshalAs(UnmanagedType.LPWStr)] public string UserName;
        }

        [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredWrite(ref CREDENTIAL credential, uint flags);

        [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credentialPtr);

        [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredDelete(string target, uint type, uint flags);

        [DllImport("advapi32.dll")]
        private static extern void CredFree(IntPtr buffer);

        public static bool Save(string target, string secret)
        {
            if (string.IsNullOrWhiteSpace(target)) return false;
            if (string.IsNullOrEmpty(secret))
            {
                Delete(target);
                return true;
            }

            byte[] bytes = Encoding.UTF8.GetBytes(secret);
            if (bytes.Length > CRED_MAX_CREDENTIAL_BLOB_SIZE) return false;

            IntPtr blob = Marshal.AllocHGlobal(bytes.Length);
            try
            {
                Marshal.Copy(bytes, 0, blob, bytes.Length);
                var credential = new CREDENTIAL
                {
                    Type = CRED_TYPE_GENERIC,
                    TargetName = target,
                    CredentialBlobSize = (uint)bytes.Length,
                    CredentialBlob = blob,
                    Persist = CRED_PERSIST_LOCAL_MACHINE,
                    UserName = Environment.UserName
                };
                return CredWrite(ref credential, 0);
            }
            catch
            {
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(blob);
            }
        }

        public static string Read(string target)
        {
            if (string.IsNullOrWhiteSpace(target)) return "";
            IntPtr ptr = IntPtr.Zero;
            try
            {
                if (!CredRead(target, CRED_TYPE_GENERIC, 0, out ptr) || ptr == IntPtr.Zero) return "";
                CREDENTIAL credential = Marshal.PtrToStructure<CREDENTIAL>(ptr);
                if (credential.CredentialBlob == IntPtr.Zero || credential.CredentialBlobSize == 0) return "";
                byte[] bytes = new byte[credential.CredentialBlobSize];
                Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
                return Encoding.UTF8.GetString(bytes);
            }
            catch
            {
                return "";
            }
            finally
            {
                if (ptr != IntPtr.Zero)
                {
                    try { CredFree(ptr); } catch { }
                }
            }
        }

        public static bool Has(string target) => !string.IsNullOrWhiteSpace(Read(target));

        public static void Delete(string target)
        {
            try { CredDelete(target, CRED_TYPE_GENERIC, 0); } catch { }
        }
    }
}
