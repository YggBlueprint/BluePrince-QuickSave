using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace YggBpQuickSave.Schema
{
    /// <summary>
    /// Reads and writes QuickSave documents in either human-readable UTF-8 JSON (Debug default)
    /// or a compressed, obfuscated binary envelope (Release default).
    /// Both Debug and Release builds transparently read both formats.
    ///
    /// Binary envelope layout (version 1):
    ///   [0..4)     Magic: "BPQS" (0x42, 0x50, 0x51, 0x53)
    ///   [4..5)     Envelope version: 0x01
    ///   [5..21)    Random 16-byte AES-CBC IV
    ///   [21..21+N) AES-256-CBC (PKCS7) ciphertext of GZip-compressed UTF-8 JSON
    ///   [21+N..+32) HMAC-SHA256 over bytes [0..21+N)
    /// </summary>
    public static class QuickSaveCodec
    {
        private static readonly byte[] Magic = { (byte)'B', (byte)'P', (byte)'Q', (byte)'S' };
        private const byte EnvelopeVersion = 1;
        private const int IvSize = 16;
        private const int MacSize = 32;
        private const int HeaderSize = 4 + 1 + IvSize; // Magic + Version + IV
        private const int AesBlockSize = 16;
        private const int MinEnvelopeSize = HeaderSize + AesBlockSize + MacSize;

        // Deterministic keys shared between Debug and Release builds so both can read each other's saves.
        private static readonly byte[] EncryptionKey = SHA256.HashData(
            Encoding.UTF8.GetBytes("BluePrince.QuickSave.v2::MountHollyEstate::EncKey"));
        private static readonly byte[] MacKey = SHA256.HashData(
            Encoding.UTF8.GetBytes("BluePrince.QuickSave.v2::MountHollyEstate::MacKey"));

        /// <summary>
        /// Debug builds write human-readable JSON; Release builds write obfuscated binary envelopes.
        /// </summary>
        public static bool UseEncryptedFormatByDefault =>
#if DEBUG
            false;
#else
            true;
#endif

        public static bool IsEncrypted(ReadOnlySpan<byte> data)
        {
            return data.Length >= Magic.Length &&
                   data[0] == Magic[0] &&
                   data[1] == Magic[1] &&
                   data[2] == Magic[2] &&
                   data[3] == Magic[3];
        }

        public static byte[] Serialize(QuickSaveDocument doc, bool? encrypt = null)
        {
            if (doc == null) throw new ArgumentNullException(nameof(doc));

            bool useEncryption = encrypt ?? UseEncryptedFormatByDefault;
            if (!useEncryption)
                return JsonSerializer.SerializeToUtf8Bytes(doc, QuickSaveJson.Options);

            byte[] compactJson = JsonSerializer.SerializeToUtf8Bytes(doc, QuickSaveJson.CompactOptions);
            byte[] compressed = CompressGZip(compactJson);

            byte[] iv = new byte[IvSize];
            RandomNumberGenerator.Fill(iv);

            byte[] ciphertext = EncryptAesCbc(compressed, iv);
            int payloadLength = HeaderSize + ciphertext.Length;
            byte[] envelope = new byte[payloadLength + MacSize];

            Buffer.BlockCopy(Magic, 0, envelope, 0, Magic.Length);
            envelope[4] = EnvelopeVersion;
            Buffer.BlockCopy(iv, 0, envelope, 5, IvSize);
            Buffer.BlockCopy(ciphertext, 0, envelope, HeaderSize, ciphertext.Length);

            using (var hmac = new HMACSHA256(MacKey))
            {
                byte[] mac = hmac.ComputeHash(envelope, 0, payloadLength);
                Buffer.BlockCopy(mac, 0, envelope, payloadLength, MacSize);
            }

            return envelope;
        }

        public static QuickSaveDocument Deserialize(byte[] data)
        {
            return Deserialize(data, out _);
        }

        public static QuickSaveDocument Deserialize(byte[] data, out bool wasEncrypted)
        {
            if (data == null || data.Length == 0)
                throw new InvalidDataException("QuickSave file is empty.");

            if (IsEncrypted(data))
            {
                wasEncrypted = true;
                return DeserializeEncrypted(data);
            }

            wasEncrypted = false;
            ReadOnlySpan<byte> jsonSpan = data;
            // Strip UTF-8 BOM if present (e.g. plain JSON hand-edited in a Windows text editor)
            if (jsonSpan.Length >= 3 && jsonSpan[0] == 0xEF && jsonSpan[1] == 0xBB && jsonSpan[2] == 0xBF)
                jsonSpan = jsonSpan.Slice(3);

            return JsonSerializer.Deserialize<QuickSaveDocument>(jsonSpan, QuickSaveJson.Options);
        }

        public static int WriteFileAtomic(string targetPath, QuickSaveDocument doc, bool? encrypt = null)
        {
            if (string.IsNullOrWhiteSpace(targetPath))
                throw new ArgumentException("Target path cannot be empty.", nameof(targetPath));

            string dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            byte[] data = Serialize(doc, encrypt);
            string tmpPath = targetPath + ".tmp";
            try
            {
                File.WriteAllBytes(tmpPath, data);
                File.Move(tmpPath, targetPath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw;
            }

            return data.Length;
        }

        public static QuickSaveDocument ReadFile(string path)
        {
            return ReadFile(path, out _, out _);
        }

        public static QuickSaveDocument ReadFile(string path, out int byteLength, out bool wasEncrypted)
        {
            byte[] data = File.ReadAllBytes(path);
            byteLength = data.Length;
            return Deserialize(data, out wasEncrypted);
        }

        private static QuickSaveDocument DeserializeEncrypted(byte[] data)
        {
            if (data.Length < MinEnvelopeSize)
                throw new InvalidDataException($"Truncated QuickSave envelope ({data.Length} bytes).");

            byte version = data[4];
            if (version != EnvelopeVersion)
                throw new InvalidDataException($"Unsupported QuickSave envelope version {version}.");

            int payloadLength = data.Length - MacSize;
            int cipherLength = payloadLength - HeaderSize;
            if (cipherLength <= 0 || (cipherLength % AesBlockSize) != 0)
                throw new InvalidDataException("Invalid QuickSave ciphertext length.");

            using (var hmac = new HMACSHA256(MacKey))
            {
                byte[] expectedMac = hmac.ComputeHash(data, 0, payloadLength);
                if (!CryptographicOperations.FixedTimeEquals(expectedMac, data.AsSpan(payloadLength, MacSize)))
                    throw new InvalidDataException("QuickSave integrity check failed (corrupt or modified file).");
            }

            byte[] iv = new byte[IvSize];
            Buffer.BlockCopy(data, 5, iv, 0, IvSize);

            byte[] compressed = DecryptAesCbc(data, HeaderSize, cipherLength, iv);
            using var compressedStream = new MemoryStream(compressed, writable: false);
            using var gzip = new GZipStream(compressedStream, CompressionMode.Decompress);
            return JsonSerializer.Deserialize<QuickSaveDocument>(gzip, QuickSaveJson.Options);
        }

        private static byte[] CompressGZip(byte[] input)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            {
                gzip.Write(input, 0, input.Length);
            }
            return output.ToArray();
        }

        private static byte[] EncryptAesCbc(byte[] plaintext, byte[] iv)
        {
            using var aes = Aes.Create();
            aes.KeySize = 256;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.Key = EncryptionKey;
            aes.IV = iv;

            using var encryptor = aes.CreateEncryptor();
            return encryptor.TransformFinalBlock(plaintext, 0, plaintext.Length);
        }

        private static byte[] DecryptAesCbc(byte[] buffer, int offset, int count, byte[] iv)
        {
            using var aes = Aes.Create();
            aes.KeySize = 256;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.Key = EncryptionKey;
            aes.IV = iv;

            using var decryptor = aes.CreateDecryptor();
            return decryptor.TransformFinalBlock(buffer, offset, count);
        }
    }
}
