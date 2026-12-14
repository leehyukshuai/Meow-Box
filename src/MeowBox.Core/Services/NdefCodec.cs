using System.Buffers.Binary;
using System.Text;
using MeowBox.Core.Models;

namespace MeowBox.Core.Services;

public static class NdefCodec
{
    // Standard NFC Forum URI Record Type Definition prefix table.
    private static readonly string[] UriPrefixes =
    [
        "", "http://www.", "https://www.", "http://", "https://", "tel:", "mailto:",
        "ftp://anonymous:anonymous@", "ftp://ftp.", "ftps://", "sftp://", "smb://", "nfs://",
        "ftp://", "dav://", "news:", "telnet://", "imap:", "rtsp://", "urn:", "pop:",
        "sip:", "sips:", "tftp:", "btspp://", "btl2cap://", "btgoep://", "tcpobex://",
        "irdaobex://", "file://", "urn:epc:id:", "urn:epc:tag:", "urn:epc:pat:",
        "urn:epc:raw:", "urn:epc:", "urn:nfc:"
    ];

    // Standard 4-byte Type 5 Capability Container for NTAG5 boost (2044B user EEPROM -> MLEN 0xFF = 2040B, Read/Write).
    private static readonly byte[] DefaultType5Cc = [0xE1, 0x40, 0xFF, 0x01];

    public static NfcParsedImage ParseType5Image(byte[] image)
    {
        Ntag5Memory.ValidateImage(image);

        var parsed = new NfcParsedImage
        {
            TotalBytes = Ntag5Memory.UserByteCount,
            Sha256 = Ntag5Memory.Sha256(image)
        };

        var tlvOffset = 0;
        if (image[0] is 0xE1 or 0xE2)
        {
            var extended = image[0] == 0xE2;
            tlvOffset = extended ? 8 : 4;
            parsed.HasCapabilityContainer = true;
            parsed.CcMagic = image[0];
            parsed.CcVersionAccess = image[1];
            parsed.CcMemorySize = image[2];
            parsed.CcFeatureFlags = image[3];
        }

        var usedBytes = tlvOffset;
        var offset = tlvOffset;
        while (offset < image.Length)
        {
            var type = image[offset++];
            if (type == 0x00)
            {
                continue;
            }

            if (type == 0xFE)
            {
                usedBytes = offset;
                break;
            }

            if (offset >= image.Length)
            {
                break;
            }

            int length = image[offset++];
            if (length == 0xFF)
            {
                if (offset + 2 > image.Length)
                {
                    break;
                }

                length = BinaryPrimitives.ReadUInt16BigEndian(image.AsSpan(offset, 2));
                offset += 2;
            }

            if (offset + length > image.Length)
            {
                break;
            }

            var value = image.AsSpan(offset, length);
            offset += length;
            usedBytes = offset;

            if (type == 0x03)
            {
                parsed.NdefByteLength += value.Length;
                ParseNdefRecords(value, parsed.Records);
            }
        }

        parsed.UsedBytes = Math.Clamp(usedBytes, 0, Ntag5Memory.UserByteCount);
        parsed.SummaryText = BuildSummary(parsed);
        return parsed;
    }

    public static byte[] EncodeType5TextImage(string text, string language = "en", byte[]? existingImage = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            throw new ArgumentException("Text content cannot be empty.", nameof(text));
        }

        var langCode = string.IsNullOrWhiteSpace(language) ? "en" : language.Trim();
        var langBytes = Encoding.ASCII.GetBytes(langCode);
        if (langBytes.Length > 0x3F)
        {
            throw new ArgumentException("Language code is too long.", nameof(language));
        }

        var textBytes = Encoding.UTF8.GetBytes(text);
        var payload = new byte[1 + langBytes.Length + textBytes.Length];
        payload[0] = (byte)langBytes.Length; // UTF-8 flag (bit 7 = 0) + language length
        Buffer.BlockCopy(langBytes, 0, payload, 1, langBytes.Length);
        Buffer.BlockCopy(textBytes, 0, payload, 1 + langBytes.Length, textBytes.Length);

        var ndefMessage = EncodeSingleWellKnownRecord((byte)'T', payload);
        return WrapInType5Image(ndefMessage, existingImage);
    }

    public static byte[] EncodeType5UriImage(string uri, byte[]? existingImage = null)
    {
        if (string.IsNullOrWhiteSpace(uri))
        {
            throw new ArgumentException("URI content cannot be empty.", nameof(uri));
        }

        var trimmed = uri.Trim();
        byte prefixIndex = 0;
        var prefixLength = 0;
        for (var i = 1; i < UriPrefixes.Length; i++)
        {
            var candidate = UriPrefixes[i];
            if (candidate.Length > prefixLength &&
                trimmed.StartsWith(candidate, StringComparison.OrdinalIgnoreCase))
            {
                prefixIndex = (byte)i;
                prefixLength = candidate.Length;
            }
        }

        var remainderBytes = Encoding.UTF8.GetBytes(trimmed[prefixLength..]);
        var payload = new byte[1 + remainderBytes.Length];
        payload[0] = prefixIndex;
        Buffer.BlockCopy(remainderBytes, 0, payload, 1, remainderBytes.Length);

        var ndefMessage = EncodeSingleWellKnownRecord((byte)'U', payload);
        return WrapInType5Image(ndefMessage, existingImage);
    }

    public static int MeasureEncodedType5Size(string kind, string content, string language = "en", byte[]? existingImage = null)
    {
        if (string.IsNullOrEmpty(content))
        {
            return ResolveCapabilityContainer(existingImage).Length;
        }

        var ccLength = ResolveCapabilityContainer(existingImage).Length;
        int payloadLength;
        if (string.Equals(kind, NfcRecordKind.Uri, StringComparison.OrdinalIgnoreCase))
        {
            var trimmed = content.Trim();
            var prefixLen = 0;
            for (var i = 1; i < UriPrefixes.Length; i++)
            {
                var candidate = UriPrefixes[i];
                if (candidate.Length > prefixLen &&
                    trimmed.StartsWith(candidate, StringComparison.OrdinalIgnoreCase))
                {
                    prefixLen = candidate.Length;
                }
            }

            payloadLength = 1 + Encoding.UTF8.GetByteCount(trimmed[prefixLen..]);
        }
        else
        {
            var langLen = Math.Min(0x3F, Encoding.ASCII.GetByteCount(string.IsNullOrWhiteSpace(language) ? "en" : language.Trim()));
            payloadLength = 1 + langLen + Encoding.UTF8.GetByteCount(content);
        }

        var recordHeaderLength = payloadLength <= 0xFF ? 4 : 7; // flags(1) + typeLen(1) + payloadLen(1|4) + type(1)
        var ndefLength = recordHeaderLength + payloadLength;
        var tlvHeaderLength = ndefLength < 0xFF ? 2 : 4; // 0x03 + (1|3)
        return ccLength + tlvHeaderLength + ndefLength + 1; // + 0xFE terminator
    }

    private static byte[] EncodeSingleWellKnownRecord(byte typeByte, byte[] payload)
    {
        var shortRecord = payload.Length <= 0xFF;
        // MB (0x80) | ME (0x40) | [SR (0x10)] | TNF Well-Known (0x01)
        var header = (byte)(0x80 | 0x40 | (shortRecord ? 0x10 : 0x00) | 0x01);
        var record = new byte[(shortRecord ? 4 : 7) + payload.Length];
        var offset = 0;
        record[offset++] = header;
        record[offset++] = 1; // Type length
        if (shortRecord)
        {
            record[offset++] = (byte)payload.Length;
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(record.AsSpan(offset, 4), (uint)payload.Length);
            offset += 4;
        }

        record[offset++] = typeByte;
        Buffer.BlockCopy(payload, 0, record, offset, payload.Length);
        return record;
    }

    private static byte[] WrapInType5Image(byte[] ndefMessage, byte[]? existingImage)
    {
        var cc = ResolveCapabilityContainer(existingImage);
        var tlvHeaderLength = ndefMessage.Length < 0xFF ? 2 : 4;
        var totalLength = cc.Length + tlvHeaderLength + ndefMessage.Length + 1;
        if (totalLength > Ntag5Memory.UserByteCount)
        {
            throw new InvalidOperationException(
                $"Encoded NDEF payload ({totalLength} bytes) exceeds NTAG5 user memory limit ({Ntag5Memory.UserByteCount} bytes).");
        }

        var image = new byte[Ntag5Memory.UserByteCount];
        Buffer.BlockCopy(cc, 0, image, 0, cc.Length);

        var offset = cc.Length;
        image[offset++] = 0x03; // NDEF Message TLV
        if (ndefMessage.Length < 0xFF)
        {
            image[offset++] = (byte)ndefMessage.Length;
        }
        else
        {
            image[offset++] = 0xFF;
            BinaryPrimitives.WriteUInt16BigEndian(image.AsSpan(offset, 2), (ushort)ndefMessage.Length);
            offset += 2;
        }

        Buffer.BlockCopy(ndefMessage, 0, image, offset, ndefMessage.Length);
        offset += ndefMessage.Length;
        image[offset] = 0xFE; // Terminator TLV
        return image;
    }

    private static byte[] ResolveCapabilityContainer(byte[]? existingImage)
    {
        if (existingImage is { Length: Ntag5Memory.UserByteCount })
        {
            if (existingImage[0] == 0xE1)
            {
                return existingImage[..4];
            }

            if (existingImage[0] == 0xE2)
            {
                return existingImage[..8];
            }
        }

        return DefaultType5Cc;
    }

    private static void ParseNdefRecords(ReadOnlySpan<byte> message, List<NfcParsedRecord> records)
    {
        var offset = 0;
        while (offset < message.Length)
        {
            var header = message[offset++];
            var shortRecord = (header & 0x10) != 0;
            var hasId = (header & 0x08) != 0;
            var tnf = header & 0x07;

            if (offset >= message.Length)
            {
                return;
            }

            var typeLength = message[offset++];
            uint payloadLength;
            if (shortRecord)
            {
                if (offset >= message.Length)
                {
                    return;
                }

                payloadLength = message[offset++];
            }
            else
            {
                if (offset + 4 > message.Length)
                {
                    return;
                }

                payloadLength = BinaryPrimitives.ReadUInt32BigEndian(message.Slice(offset, 4));
                offset += 4;
            }

            var idLength = 0;
            if (hasId)
            {
                if (offset >= message.Length)
                {
                    return;
                }

                idLength = message[offset++];
            }

            var required = (long)typeLength + idLength + payloadLength;
            if (required > int.MaxValue || offset + required > message.Length)
            {
                return;
            }

            var typeSpan = message.Slice(offset, typeLength);
            offset += typeLength;
            offset += idLength;
            var payload = message.Slice(offset, (int)payloadLength);
            offset += (int)payloadLength;

            var typeText = Encoding.ASCII.GetString(typeSpan);
            records.Add(DecodeRecord(tnf, typeText, payload));

            if ((header & 0x40) != 0) // ME (Message End)
            {
                return;
            }
        }
    }

    private static NfcParsedRecord DecodeRecord(int tnf, string typeText, ReadOnlySpan<byte> payload)
    {
        var previewHex = FormatPreviewHex(payload);

        if (tnf == 1 && typeText == "U" && !payload.IsEmpty)
        {
            var prefixIndex = payload[0];
            var prefix = prefixIndex < UriPrefixes.Length ? UriPrefixes[prefixIndex] : string.Empty;
            var uri = prefix + Encoding.UTF8.GetString(payload[1..]);
            return new NfcParsedRecord
            {
                Kind = NfcRecordKind.Uri,
                Tnf = tnf,
                Type = typeText,
                Value = uri,
                PayloadLength = payload.Length,
                PreviewHex = previewHex
            };
        }

        if (tnf == 1 && typeText == "T" && !payload.IsEmpty)
        {
            var status = payload[0];
            var langLength = status & 0x3F;
            if (1 + langLength <= payload.Length)
            {
                var language = Encoding.ASCII.GetString(payload.Slice(1, langLength));
                var textBytes = payload[(1 + langLength)..];
                var encoding = (status & 0x80) != 0 ? Encoding.BigEndianUnicode : Encoding.UTF8;
                return new NfcParsedRecord
                {
                    Kind = NfcRecordKind.Text,
                    Tnf = tnf,
                    Type = typeText,
                    Language = language,
                    Value = encoding.GetString(textBytes),
                    PayloadLength = payload.Length,
                    PreviewHex = previewHex
                };
            }
        }

        var printable = ExtractPrintableAsciiOrUtf8(payload);
        return new NfcParsedRecord
        {
            Kind = NfcRecordKind.Other,
            Tnf = tnf,
            Type = typeText,
            Value = printable,
            PayloadLength = payload.Length,
            PreviewHex = previewHex
        };
    }

    private static string ExtractPrintableAsciiOrUtf8(ReadOnlySpan<byte> payload)
    {
        if (payload.IsEmpty)
        {
            return string.Empty;
        }

        var slice = payload[..Math.Min(payload.Length, 128)];
        var sb = new StringBuilder(slice.Length);
        foreach (var b in slice)
        {
            sb.Append(b is >= 0x20 and <= 0x7E ? (char)b : '.');
        }

        return sb.ToString();
    }

    private static string FormatPreviewHex(ReadOnlySpan<byte> data)
    {
        const int maxBytes = 32;
        var shown = data[..Math.Min(data.Length, maxBytes)];
        var hex = Convert.ToHexString(shown);
        if (hex.Length <= 2)
        {
            return hex;
        }

        var sb = new StringBuilder(hex.Length + (hex.Length / 2));
        for (var i = 0; i < hex.Length; i += 2)
        {
            if (i > 0)
            {
                sb.Append(' ');
            }

            sb.Append(hex, i, 2);
        }

        if (data.Length > maxBytes)
        {
            sb.Append(" ...");
        }

        return sb.ToString();
    }

    private static string BuildSummary(NfcParsedImage parsed)
    {
        if (parsed.Records.Count == 0)
        {
            return ResourceStringService.GetString("Nfc.Summary.Empty", "No NDEF records found");
        }

        var first = parsed.Records[0];
        var label = first.Kind switch
        {
            NfcRecordKind.Uri => $"URI: {first.Value}",
            NfcRecordKind.Text => string.IsNullOrEmpty(first.Language)
                ? first.Value
                : $"[{first.Language}] {first.Value}",
            _ => string.IsNullOrWhiteSpace(first.Type)
                ? $"TNF={first.Tnf} ({first.PayloadLength} B)"
                : $"{first.Type} ({first.PayloadLength} B)"
        };

        return parsed.Records.Count > 1
            ? $"{label} (+{parsed.Records.Count - 1})"
            : label;
    }
}
