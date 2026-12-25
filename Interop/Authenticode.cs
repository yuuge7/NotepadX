using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace NotepadX.Interop;

/// <summary>
/// Reads who signed a file. NotepadX is signed with a self-signed certificate, which
/// Windows does not trust by itself, so "is it trusted" is the wrong question. What can be
/// checked is that the file is intact and carries the same key as the copy already running.
/// </summary>
internal static class Authenticode
{
    private const uint TRUST_E_NOSIGNATURE = 0x800B0100;
    private const uint CERT_E_UNTRUSTEDROOT = 0x800B0109;
    private const uint CERT_E_CHAINING = 0x800B010A;

    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public int cbStruct;
        [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public int cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    private const uint WTD_UI_NONE = 2;
    private const uint WTD_CHOICE_FILE = 1;
    private const uint WTD_STATEACTION_VERIFY = 1;
    private const uint WTD_STATEACTION_CLOSE = 2;
    private const uint WTD_CACHE_ONLY_URL_RETRIEVAL = 0x1000;   // never goes online for this

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern uint WinVerifyTrust(IntPtr hwnd, in Guid action, ref WINTRUST_DATA data);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr stateData);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(
        IntPtr provData, uint signer, [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterSignerIndex);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint index);

    public enum SignatureState { Unsigned, Intact, Broken }

    /// <summary>
    /// The signing certificate, taken from the very signature that was verified. An untrusted
    /// root still counts as intact: Windows only gets as far as judging the certificate once
    /// the file's contents have matched the signature.
    /// </summary>
    public static (SignatureState State, X509Certificate2? Signer) Inspect(string path)
    {
        var file = new WINTRUST_FILE_INFO { cbStruct = Marshal.SizeOf<WINTRUST_FILE_INFO>(), pcwszFilePath = path };
        IntPtr pFile = Marshal.AllocHGlobal(file.cbStruct);
        Marshal.StructureToPtr(file, pFile, false);

        var data = new WINTRUST_DATA
        {
            cbStruct = Marshal.SizeOf<WINTRUST_DATA>(),
            dwUIChoice = WTD_UI_NONE,
            dwUnionChoice = WTD_CHOICE_FILE,
            pFile = pFile,
            dwStateAction = WTD_STATEACTION_VERIFY,
            dwProvFlags = WTD_CACHE_ONLY_URL_RETRIEVAL
        };

        try
        {
            uint result = WinVerifyTrust(new IntPtr(-1), GenericVerifyV2, ref data);
            if (result == TRUST_E_NOSIGNATURE) return (SignatureState.Unsigned, null);
            if (result is not (0 or CERT_E_UNTRUSTEDROOT or CERT_E_CHAINING)) return (SignatureState.Broken, null);

            var signer = SignerFrom(data.hWVTStateData);
            return signer is null ? (SignatureState.Broken, null) : (SignatureState.Intact, signer);
        }
        finally
        {
            data.dwStateAction = WTD_STATEACTION_CLOSE;
            WinVerifyTrust(new IntPtr(-1), GenericVerifyV2, ref data);
            Marshal.DestroyStructure<WINTRUST_FILE_INFO>(pFile);
            Marshal.FreeHGlobal(pFile);
        }
    }

    private static X509Certificate2? SignerFrom(IntPtr state)
    {
        if (state == IntPtr.Zero) return null;
        IntPtr provider = WTHelperProvDataFromStateData(state);
        if (provider == IntPtr.Zero) return null;
        IntPtr signer = WTHelperGetProvSignerFromChain(provider, 0, false, 0);
        if (signer == IntPtr.Zero) return null;
        IntPtr cert = WTHelperGetProvCertFromChain(signer, 0);
        if (cert == IntPtr.Zero) return null;

        // CRYPT_PROVIDER_CERT starts with a DWORD size, then the certificate context pointer.
        IntPtr context = Marshal.ReadIntPtr(cert, IntPtr.Size);
        return context == IntPtr.Zero ? null : new X509Certificate2(context);
    }

    /// <summary>
    /// Whether <paramref name="candidate"/> may replace <paramref name="reference"/>. A signed
    /// app only accepts a file signed with the same key; one built without a key has nothing
    /// to compare against, and relies on the checksum alone.
    /// </summary>
    public static bool IsSamePublisher(string candidate, string reference)
    {
        var (referenceState, expected) = Inspect(reference);
        using (expected)
        {
            if (referenceState == SignatureState.Unsigned) return true;
            if (expected is null) return false;

            var (state, actual) = Inspect(candidate);
            using (actual)
            {
                return state == SignatureState.Intact && actual is not null &&
                       actual.PublicKey.ExportSubjectPublicKeyInfo().AsSpan()
                             .SequenceEqual(expected.PublicKey.ExportSubjectPublicKeyInfo());
            }
        }
    }
}
