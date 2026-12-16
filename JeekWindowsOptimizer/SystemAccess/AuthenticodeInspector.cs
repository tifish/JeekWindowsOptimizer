using System.Diagnostics;
using System.Runtime.InteropServices;

namespace JeekWindowsOptimizer;

internal readonly record struct FileSignatureMetadata(
    string? SignerSubject,
    string? CertificateThumbprint,
    string? CompanyName,
    string? ProductName,
    string? FileDescription
)
{
    public bool HasSigner =>
        !string.IsNullOrWhiteSpace(SignerSubject) || !string.IsNullOrWhiteSpace(CertificateThumbprint);

    public bool IsMicrosoftWhqlSigned =>
        SignerSubject is not null
        && SignerSubject.Contains(
            "Microsoft Windows Hardware Compatibility Publisher",
            StringComparison.OrdinalIgnoreCase
        );

    public bool IsMicrosoftSigned =>
        SignerSubject is not null
        && (
            SignerSubject.Contains("Microsoft Corporation", StringComparison.OrdinalIgnoreCase)
            || SignerSubject.Contains("Microsoft Windows", StringComparison.OrdinalIgnoreCase)
            || SignerSubject.Equals("Microsoft", StringComparison.OrdinalIgnoreCase)
        );
}

/// <summary>
/// AOT-safe Win32 Authenticode embedded certificate &amp; PE version metadata reader.
/// Extracts the signer certificate Subject and SHA-1 thumbprint directly from the embedded
/// PKCS#7 SignedData structure without network access and even if the signing certificate has
/// expired (for example older YunTian binaries whose timestamp/certificate expired).
/// </summary>
internal static class AuthenticodeInspector
{
    private const uint CertQueryObjectFile = 0x00000001;
    private const uint CertQueryContentFlagPkcs7SignedEmbedded = 1u << 10;
    private const uint CertQueryFormatFlagBinary = 1u << 1;
    private const uint X509AsnEncoding = 0x00000001;
    private const uint Pkcs7AsnEncoding = 0x00010000;
    private const uint EncodingType = X509AsnEncoding | Pkcs7AsnEncoding;
    private const uint CmsgSignerInfoParam = 6;
    private const uint CertFindSubjectCert = 0x000B0000;
    private const uint CertNameSimpleDisplayType = 4;
    private const uint CertSha1HashPropId = 3;

    public static FileSignatureMetadata Inspect(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return default;

        string? company = null;
        string? product = null;
        string? description = null;
        try
        {
            var ver = FileVersionInfo.GetVersionInfo(filePath);
            company = NormalizeMetadataString(ver.CompanyName);
            product = NormalizeMetadataString(ver.ProductName);
            description = NormalizeMetadataString(ver.FileDescription);
        }
        catch
        {
            // Ignore unreadable PE version resources.
        }

        var (signer, thumbprint) = TryReadEmbeddedSigner(filePath);
        return new FileSignatureMetadata(signer, thumbprint, company, product, description);
    }

    private static string? NormalizeMetadataString(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        return value.Trim();
    }

    private static (string? SignerSubject, string? Thumbprint) TryReadEmbeddedSigner(string filePath)
    {
        IntPtr certStore = IntPtr.Zero;
        IntPtr cryptMsg = IntPtr.Zero;
        IntPtr certContext = IntPtr.Zero;
        IntPtr signerInfoBuffer = IntPtr.Zero;

        try
        {
            if (
                !CryptQueryObject(
                    CertQueryObjectFile,
                    filePath,
                    CertQueryContentFlagPkcs7SignedEmbedded,
                    CertQueryFormatFlagBinary,
                    0,
                    out _,
                    out _,
                    out _,
                    out certStore,
                    out cryptMsg,
                    IntPtr.Zero
                )
            )
            {
                return (null, null);
            }

            if (certStore == IntPtr.Zero || cryptMsg == IntPtr.Zero)
                return (null, null);

            uint signerInfoSize = 0;
            if (!CryptMsgGetParam(cryptMsg, CmsgSignerInfoParam, 0, IntPtr.Zero, ref signerInfoSize) || signerInfoSize == 0)
                return (null, null);

            signerInfoBuffer = Marshal.AllocHGlobal((int)signerInfoSize);
            if (!CryptMsgGetParam(cryptMsg, CmsgSignerInfoParam, 0, signerInfoBuffer, ref signerInfoSize))
                return (null, null);

            var signerHeader = Marshal.PtrToStructure<CmsgSignerInfoHeader>(signerInfoBuffer);
            var lookupInfo = new CertInfoLookup
            {
                SerialNumber = signerHeader.SerialNumber,
                Issuer = signerHeader.Issuer,
            };

            certContext = CertFindCertificateInStore(
                certStore,
                EncodingType,
                0,
                CertFindSubjectCert,
                ref lookupInfo,
                IntPtr.Zero
            );
            if (certContext == IntPtr.Zero)
                return (null, null);

            var subject = ReadSimpleName(certContext);
            var thumbprint = ReadSha1Thumbprint(certContext);
            return (subject, thumbprint);
        }
        catch
        {
            return (null, null);
        }
        finally
        {
            if (signerInfoBuffer != IntPtr.Zero)
                Marshal.FreeHGlobal(signerInfoBuffer);
            if (certContext != IntPtr.Zero)
                CertFreeCertificateContext(certContext);
            if (cryptMsg != IntPtr.Zero)
                CryptMsgClose(cryptMsg);
            if (certStore != IntPtr.Zero)
                CertCloseStore(certStore, 0);
        }
    }

    private static unsafe string? ReadSimpleName(IntPtr certContext)
    {
        var needed = CertGetNameStringW(
            certContext,
            CertNameSimpleDisplayType,
            0,
            IntPtr.Zero,
            null,
            0
        );
        if (needed <= 1 || needed > 4096)
            return null;

        var chars = new char[needed];
        fixed (char* ptr = chars)
        {
            var written = CertGetNameStringW(
                certContext,
                CertNameSimpleDisplayType,
                0,
                IntPtr.Zero,
                ptr,
                needed
            );
            if (written <= 1)
                return null;
            return new string(chars, 0, (int)written - 1).Trim();
        }
    }

    private static unsafe string? ReadSha1Thumbprint(IntPtr certContext)
    {
        uint size = 20;
        var hash = new byte[size];
        fixed (byte* ptr = hash)
        {
            if (!CertGetCertificateContextProperty(certContext, CertSha1HashPropId, ptr, ref size) || size == 0)
                return null;
        }

        return Convert.ToHexString(hash.AsSpan(0, (int)size));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CryptoApiBlob
    {
        public uint CbData;
        public IntPtr PbData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CryptAlgorithmIdentifier
    {
        public IntPtr PszObjId;
        public CryptoApiBlob Parameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CryptBitBlob
    {
        public uint CbData;
        public IntPtr PbData;
        public uint CUnusedBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CertPublicKeyInfo
    {
        public CryptAlgorithmIdentifier Algorithm;
        public CryptBitBlob PublicKey;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint DwLowDateTime;
        public uint DwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CmsgSignerInfoHeader
    {
        public uint DwVersion;
        public CryptoApiBlob Issuer;
        public CryptoApiBlob SerialNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CertInfoLookup
    {
        public uint DwVersion;
        public CryptoApiBlob SerialNumber;
        public CryptAlgorithmIdentifier SignatureAlgorithm;
        public CryptoApiBlob Issuer;
        public FileTime NotBefore;
        public FileTime NotAfter;
        public CryptoApiBlob Subject;
        public CertPublicKeyInfo SubjectPublicKeyInfo;
        public CryptBitBlob IssuerUniqueId;
        public CryptBitBlob SubjectUniqueId;
        public uint CExtension;
        public IntPtr RgExtension;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptQueryObject(
        uint dwObjectType,
        [MarshalAs(UnmanagedType.LPWStr)] string pvObject,
        uint dwExpectedContentTypeFlags,
        uint dwExpectedFormatTypeFlags,
        uint dwFlags,
        out uint pdwMsgAndCertEncodingType,
        out uint pdwContentType,
        out uint pdwFormatType,
        out IntPtr phCertStore,
        out IntPtr phMsg,
        IntPtr ppvContext
    );

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptMsgGetParam(
        IntPtr hCryptMsg,
        uint dwParamType,
        uint dwIndex,
        IntPtr pvData,
        ref uint pcbData
    );

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern IntPtr CertFindCertificateInStore(
        IntPtr hCertStore,
        uint dwCertEncodingType,
        uint dwFindFlags,
        uint dwFindType,
        ref CertInfoLookup pvFindPara,
        IntPtr pPrevCertContext
    );

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern unsafe uint CertGetNameStringW(
        IntPtr pCertContext,
        uint dwType,
        uint dwFlags,
        IntPtr pvTypePara,
        char* pszNameString,
        uint cchNameString
    );

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool CertGetCertificateContextProperty(
        IntPtr pCertContext,
        uint dwPropId,
        byte* pvData,
        ref uint pcbData
    );

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CertFreeCertificateContext(IntPtr pCertContext);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptMsgClose(IntPtr hCryptMsg);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CertCloseStore(IntPtr hCertStore, uint dwFlags);
}
