using System;
using System.Security.Cryptography;
using System.Text;

namespace LibrePlay.App.IosControl
{
    /// <summary>
    /// Protects the .p12 password at rest with Windows DPAPI (per-user). The password is
    /// needed on every re-sign (including the unattended 7-day refresh), so it can't be a
    /// one-way hash — DPAPI ties the ciphertext to the current Windows account instead.
    /// </summary>
    public static class P12Protector
    {
        public static string Protect(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return null;
            var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(bytes);
        }

        public static string Unprotect(string protectedBase64)
        {
            if (string.IsNullOrEmpty(protectedBase64)) return null;
            try
            {
                var bytes = ProtectedData.Unprotect(
                    Convert.FromBase64String(protectedBase64), null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(bytes);
            }
            catch { return null; }   // machine/account changed — user re-imports the identity
        }
    }
}
