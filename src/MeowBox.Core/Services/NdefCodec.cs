using System.Buffers.Binary;
using System.Text;
using MeowBox.Core.Models;

namespace MeowBox.Core.Services;

public static class NdefCodec
{
    public const string AndroidAppType = "android.com:pkg";
    public const string WifiWscMimeType = "application/vnd.wfa.wsc";
    public const string VCardMimeType = "text/vcard";
    public const string LegacyVCardMimeType = "text/x-vcard";

    private const ushort WscAttrCredential = 0x100E;
    private const ushort WscAttrNetworkIndex = 0x1026;
    private const ushort WscAttrSsid = 0x1045;
    private const ushort WscAttrAuthType = 0x1003;
    private const ushort WscAttrEncType = 0x100F;
    private const ushort WscAttrNetworkKey = 0x1027;
    private const ushort WscAttrMacAddress = 0x1020;

    private const ushort WscAuthOpen = 0x0001;
    private const ushort WscAuthWpaPersonal = 0x0002;
    private const ushort WscAuthShared = 0x0004;
    private const ushort WscAuthWpa2Personal = 0x0020;
    private const ushort WscAuthWpa3Sae = 0x0040;

    private const ushort WscEncNone = 0x0001;
    private const ushort WscEncWep = 0x0002;
    private const ushort WscEncTkip = 0x0004;
    private const ushort WscEncAes = 0x0008;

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

    public static byte[] EncodeType5BlankImage(byte[]? existingImage = null) =>
        WrapInType5Image([], existingImage);

    public static byte[] EncodeType5AndroidAppImage(string packageName, byte[]? existingImage = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageName);
        var payload = Encoding.UTF8.GetBytes(packageName.Trim());
        return WrapInType5Image(EncodeSingleRecord(0x04, AndroidAppType, payload), existingImage);
    }

    public static int MeasureEncodedType5AndroidAppSize(string packageName, byte[]? existingImage = null)
    {
        var ccLength = ResolveCapabilityContainer(existingImage).Length;
        return string.IsNullOrWhiteSpace(packageName)
            ? ccLength
            : MeasureRecordType5Size(ccLength, AndroidAppType, Encoding.UTF8.GetByteCount(packageName.Trim()));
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

        var ndefMessage = EncodeSingleRecord(0x01, "T", payload);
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
                trimmed.StartsWith(candidate, StringComparison.Ordinal))
            {
                prefixIndex = (byte)i;
                prefixLength = candidate.Length;
            }
        }

        var remainderBytes = Encoding.UTF8.GetBytes(trimmed[prefixLength..]);
        var payload = new byte[1 + remainderBytes.Length];
        payload[0] = prefixIndex;
        Buffer.BlockCopy(remainderBytes, 0, payload, 1, remainderBytes.Length);

        var ndefMessage = EncodeSingleRecord(0x01, "U", payload);
        return WrapInType5Image(ndefMessage, existingImage);
    }

    public static byte[] EncodeType5WifiImage(NfcWifiConfig config, byte[]? existingImage = null)
    {
        var wscPayload = EncodeWifiWscPayload(config);
        var ndefMessage = EncodeSingleRecord(0x02, WifiWscMimeType, wscPayload);
        return WrapInType5Image(ndefMessage, existingImage);
    }

    public static byte[] EncodeWifiWscPayload(NfcWifiConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var ssid = config.Ssid?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(ssid))
        {
            throw new ArgumentException("Wi-Fi SSID cannot be empty.", nameof(config));
        }

        var ssidBytes = Encoding.UTF8.GetBytes(ssid);
        if (ssidBytes.Length > 32)
        {
            throw new ArgumentException("Wi-Fi SSID cannot exceed 32 UTF-8 bytes.", nameof(config));
        }

        var password = config.AuthType == NfcWifiAuthType.Open ? string.Empty : (config.Password ?? string.Empty);
        if (config.AuthType != NfcWifiAuthType.Open && string.IsNullOrEmpty(password))
        {
            throw new ArgumentException("Wi-Fi password is required for secured networks.", nameof(config));
        }

        var passwordBytes = Encoding.UTF8.GetBytes(password);
        if (passwordBytes.Length > 64)
        {
            throw new ArgumentException("Wi-Fi password cannot exceed 64 UTF-8 bytes.", nameof(config));
        }

        var (authType, encType) = config.AuthType switch
        {
            NfcWifiAuthType.Open => (WscAuthOpen, WscEncNone),
            NfcWifiAuthType.Wep => (WscAuthOpen, WscEncWep),
            NfcWifiAuthType.Wpa => (WscAuthWpaPersonal, (ushort)(WscEncAes | WscEncTkip)),
            _ => (WscAuthWpa2Personal, WscEncAes)
        };

        var inner = new List<byte>(64 + ssidBytes.Length + passwordBytes.Length);
        AppendWscTlv(inner, WscAttrNetworkIndex, [0x01]);
        AppendWscTlv(inner, WscAttrSsid, ssidBytes);
        AppendWscTlvUInt16(inner, WscAttrAuthType, authType);
        AppendWscTlvUInt16(inner, WscAttrEncType, encType);
        if (passwordBytes.Length > 0)
        {
            AppendWscTlv(inner, WscAttrNetworkKey, passwordBytes);
        }

        AppendWscTlv(inner, WscAttrMacAddress, [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF]);

        var result = new byte[4 + inner.Count];
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(0, 2), WscAttrCredential);
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(2, 2), (ushort)inner.Count);
        inner.CopyTo(result, 4);
        return result;
    }

    public static bool TryParseWscPayload(ReadOnlySpan<byte> payload, out NfcWifiConfig config)
    {
        config = new NfcWifiConfig(string.Empty);
        if (payload.Length < 4)
        {
            return false;
        }

        var span = payload;
        var firstAttr = BinaryPrimitives.ReadUInt16BigEndian(span[..2]);
        var firstLen = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(2, 2));
        if (firstAttr == WscAttrCredential && 4 + firstLen <= span.Length)
        {
            span = span.Slice(4, firstLen);
        }

        string? ssid = null;
        var password = string.Empty;
        ushort? authType = null;
        ushort? encType = null;

        var offset = 0;
        while (offset + 4 <= span.Length)
        {
            var attrType = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(offset, 2));
            var attrLen = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(offset + 2, 2));
            offset += 4;
            if (offset + attrLen > span.Length)
            {
                break;
            }

            var value = span.Slice(offset, attrLen);
            offset += attrLen;

            switch (attrType)
            {
                case WscAttrSsid:
                    ssid = Encoding.UTF8.GetString(value);
                    break;
                case WscAttrNetworkKey:
                    password = Encoding.UTF8.GetString(value);
                    break;
                case WscAttrAuthType when value.Length == 2:
                    authType = BinaryPrimitives.ReadUInt16BigEndian(value);
                    break;
                case WscAttrEncType when value.Length == 2:
                    encType = BinaryPrimitives.ReadUInt16BigEndian(value);
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(ssid))
        {
            return false;
        }

        var resolvedAuth = ResolveWifiAuthType(authType, encType, !string.IsNullOrEmpty(password));
        config = new NfcWifiConfig(ssid, password, resolvedAuth);
        return true;
    }

    public static bool TryParseWifiQrText(string? text, out NfcWifiConfig config)
    {
        config = new NfcWifiConfig(string.Empty);
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        if (!trimmed.StartsWith("WIFI:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var body = trimmed[5..];
        string? ssid = null;
        var password = string.Empty;
        string? typeToken = null;

        var idx = 0;
        while (idx < body.Length)
        {
            if (body[idx] == ';')
            {
                idx++;
                continue;
            }

            var colon = body.IndexOf(':', idx);
            if (colon < 0)
            {
                break;
            }

            var key = body[idx..colon].Trim();
            idx = colon + 1;

            var sb = new StringBuilder();
            while (idx < body.Length)
            {
                var ch = body[idx++];
                if (ch == '\\' && idx < body.Length)
                {
                    sb.Append(body[idx++]);
                    continue;
                }

                if (ch == ';')
                {
                    break;
                }

                sb.Append(ch);
            }

            var val = sb.ToString();
            if (key.Equals("S", StringComparison.OrdinalIgnoreCase))
            {
                ssid = val;
            }
            else if (key.Equals("P", StringComparison.OrdinalIgnoreCase))
            {
                password = val;
            }
            else if (key.Equals("T", StringComparison.OrdinalIgnoreCase))
            {
                typeToken = val;
            }
        }

        if (string.IsNullOrWhiteSpace(ssid))
        {
            return false;
        }

        var auth = typeToken?.Trim().ToUpperInvariant() switch
        {
            "NOPASS" or "NONE" or "" when string.IsNullOrEmpty(password) => NfcWifiAuthType.Open,
            "WEP" => NfcWifiAuthType.Wep,
            "WPA" => NfcWifiAuthType.Wpa,
            _ => string.IsNullOrEmpty(password) && string.IsNullOrEmpty(typeToken)
                ? NfcWifiAuthType.Open
                : NfcWifiAuthType.Wpa2Wpa3
        };

        config = new NfcWifiConfig(ssid, password, auth);
        return true;
    }

    public static int MeasureEncodedType5WifiSize(NfcWifiConfig config, byte[]? existingImage = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var ccLength = ResolveCapabilityContainer(existingImage).Length;
        var ssidBytes = Encoding.UTF8.GetByteCount(config.Ssid?.Trim() ?? string.Empty);
        var passwordBytes = config.AuthType == NfcWifiAuthType.Open
            ? 0
            : Encoding.UTF8.GetByteCount(config.Password ?? string.Empty);

        // Credential TLV header (4) + NetworkIndex (5) + SSID (4+n) + Auth (6) + Enc (6) + [Key (4+p)] + MAC (10)
        var wscPayloadLength = 4 + 5 + (4 + ssidBytes) + 6 + 6 + (passwordBytes > 0 ? 4 + passwordBytes : 0) + 10;
        return MeasureRecordType5Size(ccLength, WifiWscMimeType, wscPayloadLength);
    }

    public static byte[] EncodeType5VCardImage(NfcVCardContact contact, byte[]? existingImage = null)
    {
        var vcardText = EncodeVCardText(contact);
        var payload = Encoding.UTF8.GetBytes(vcardText);
        var ndefMessage = EncodeSingleRecord(0x02, VCardMimeType, payload);
        return WrapInType5Image(ndefMessage, existingImage);
    }

    public static string EncodeVCardText(NfcVCardContact contact)
    {
        ArgumentNullException.ThrowIfNull(contact);
        var name = contact.Name?.Trim() ?? string.Empty;
        var phone = contact.Phone?.Trim() ?? string.Empty;
        var email = contact.Email?.Trim() ?? string.Empty;
        var website = NormalizeWebUrl(contact.Website ?? string.Empty);
        var org = contact.Organization?.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(name) &&
            string.IsNullOrEmpty(phone) &&
            string.IsNullOrEmpty(email) &&
            string.IsNullOrEmpty(website))
        {
            throw new ArgumentException("Contact card must contain at least one field.", nameof(contact));
        }

        var displayName = !string.IsNullOrEmpty(name)
            ? name
            : !string.IsNullOrEmpty(phone)
                ? phone
                : !string.IsNullOrEmpty(email)
                    ? email
                    : website;

        var escapedName = EscapeVCardValue(displayName);
        var sb = new StringBuilder();
        sb.Append("BEGIN:VCARD\r\n");
        sb.Append("VERSION:3.0\r\n");
        sb.Append("FN:").Append(escapedName).Append("\r\n");
        sb.Append("N:").Append(escapedName).Append(";;;;\r\n");
        if (!string.IsNullOrEmpty(org))
        {
            sb.Append("ORG:").Append(EscapeVCardValue(org)).Append("\r\n");
        }

        if (!string.IsNullOrEmpty(phone))
        {
            sb.Append("TEL;TYPE=CELL:").Append(phone.Replace("\r", string.Empty).Replace("\n", string.Empty)).Append("\r\n");
        }

        if (!string.IsNullOrEmpty(email))
        {
            sb.Append("EMAIL:").Append(email.Replace("\r", string.Empty).Replace("\n", string.Empty)).Append("\r\n");
        }

        if (!string.IsNullOrEmpty(website))
        {
            sb.Append("URL:").Append(website.Replace("\r", string.Empty).Replace("\n", string.Empty)).Append("\r\n");
        }

        sb.Append("END:VCARD");
        return sb.ToString();
    }

    public static bool TryParseVCard(string? text, out NfcVCardContact contact)
    {
        contact = new NfcVCardContact(string.Empty);
        if (string.IsNullOrWhiteSpace(text) ||
            !text.Contains("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Unfold RFC 2426 folded lines (CRLF + space/tab).
        var unfolded = text.Replace("\r\n ", string.Empty)
            .Replace("\r\n\t", string.Empty)
            .Replace("\n ", string.Empty)
            .Replace("\n\t", string.Empty);

        var name = string.Empty;
        var structuredName = string.Empty;
        var phone = string.Empty;
        var email = string.Empty;
        var website = string.Empty;
        var org = string.Empty;

        var lines = unfolded.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawLine in lines)
        {
            var colon = rawLine.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var header = rawLine[..colon].Trim();
            var value = rawLine[(colon + 1)..].Trim();
            var propName = header.Split(';')[0].Trim().ToUpperInvariant();

            switch (propName)
            {
                case "FN" when string.IsNullOrEmpty(name):
                    name = UnescapeVCardValue(value);
                    break;
                case "N" when string.IsNullOrEmpty(structuredName):
                    var parts = value.Split(';').Select(UnescapeVCardValue).Where(p => !string.IsNullOrWhiteSpace(p));
                    structuredName = string.Join(" ", parts);
                    break;
                case "TEL" when string.IsNullOrEmpty(phone):
                    phone = UnescapeVCardValue(value);
                    break;
                case "EMAIL" when string.IsNullOrEmpty(email):
                    email = UnescapeVCardValue(value);
                    break;
                case "URL" when string.IsNullOrEmpty(website):
                    website = UnescapeVCardValue(value);
                    break;
                case "ORG" when string.IsNullOrEmpty(org):
                    org = UnescapeVCardValue(value);
                    break;
            }
        }

        var resolvedName = !string.IsNullOrEmpty(name) ? name : structuredName;
        if (string.IsNullOrEmpty(resolvedName) &&
            string.IsNullOrEmpty(phone) &&
            string.IsNullOrEmpty(email) &&
            string.IsNullOrEmpty(website))
        {
            return false;
        }

        contact = new NfcVCardContact(resolvedName, phone, email, website, org);
        return true;
    }

    public static int MeasureEncodedType5VCardSize(NfcVCardContact contact, byte[]? existingImage = null)
    {
        ArgumentNullException.ThrowIfNull(contact);
        var ccLength = ResolveCapabilityContainer(existingImage).Length;
        if (string.IsNullOrWhiteSpace(contact.Name) &&
            string.IsNullOrWhiteSpace(contact.Phone) &&
            string.IsNullOrWhiteSpace(contact.Email) &&
            string.IsNullOrWhiteSpace(contact.Website))
        {
            return ccLength;
        }

        var payloadLength = Encoding.UTF8.GetByteCount(EncodeVCardText(contact));
        return MeasureRecordType5Size(ccLength, VCardMimeType, payloadLength);
    }

    public static string NormalizeWebUrl(string? input)
    {
        var trimmed = input?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed))
        {
            return string.Empty;
        }

        var colon = trimmed.IndexOf(':');
        if (colon > 0 && Uri.CheckSchemeName(trimmed[..colon]))
        {
            // A bare host with a port, e.g. example.com:8080/path, still needs a scheme.
            var port = trimmed[(colon + 1)..].Split(['/', '?', '#'], 2)[0];
            if (!ushort.TryParse(port, out _) ||
                (!trimmed[..colon].Contains('.') && !trimmed[..colon].Equals("localhost", StringComparison.OrdinalIgnoreCase)))
            {
                return trimmed;
            }
        }

        return "https://" + trimmed;
    }

    public static string NormalizeTelUri(string? phone)
    {
        var trimmed = phone?.Trim() ?? string.Empty;
        if (trimmed.StartsWith("tel:", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[4..].Trim();
        }

        var compact = new string(trimmed.Where(c => !char.IsWhiteSpace(c)).ToArray());
        return string.IsNullOrEmpty(compact) ? string.Empty : "tel:" + compact;
    }

    public static string NormalizeSmsUri(string? phone, string? body)
    {
        var number = phone?.Trim() ?? string.Empty;
        if (number.StartsWith("sms:", StringComparison.OrdinalIgnoreCase))
        {
            number = number[4..];
        }

        var compact = new string(number.Where(c => !char.IsWhiteSpace(c)).ToArray());
        if (compact.Length == 0)
        {
            return string.Empty;
        }

        return string.IsNullOrEmpty(body) ? "sms:" + compact : $"sms:{compact}?body={Uri.EscapeDataString(body)}";
    }

    public static bool IsCustomUri(string value)
    {
        var colon = value.IndexOf(':');
        if (colon <= 0 || !Uri.CheckSchemeName(value[..colon]) || value.Any(char.IsWhiteSpace))
        {
            return false;
        }

        return value[..colon].ToLowerInvariant() is not ("http" or "https" or "tel" or "mailto" or "sms")
            && (value[(colon + 1)..] == "//" || Uri.TryCreate(value, UriKind.Absolute, out _));
    }

    public static string NormalizeMailtoUri(string? email)
    {
        var trimmed = email?.Trim() ?? string.Empty;
        if (trimmed.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[7..].Trim();
        }

        return string.IsNullOrEmpty(trimmed) ? string.Empty : "mailto:" + trimmed;
    }

    public static NfcDetectedScenario DetectScenario(byte[] image)
    {
        var parsed = ParseType5Image(image);
        return DetectScenario(parsed.Records);
    }

    public static NfcDetectedScenario DetectScenario(IReadOnlyList<NfcParsedRecord>? records)
    {
        if (records is null || records.Count == 0)
        {
            return new NfcDetectedScenario(NfcTagScenarioKind.Empty);
        }

        // 1. Xiaomi Share / Mi Connect factory tag detection across all records.
        foreach (var record in records)
        {
            if (IsXiaomiShareRecord(record))
            {
                return new NfcDetectedScenario(NfcTagScenarioKind.XiaomiShare, "com.xiaomi.mi_connect_service");
            }
        }

        var app = records.FirstOrDefault(record => record.Kind == NfcRecordKind.AndroidApp ||
            (record.Tnf == 4 && record.Type == AndroidAppType));
        if (app is not null)
        {
            return new NfcDetectedScenario(NfcTagScenarioKind.AndroidApp, app.Value);
        }

        // 2. Wi-Fi Simple Configuration (WSC MIME) or QR-style WIFI: payload.
        foreach (var record in records)
        {
            if (string.Equals(record.Kind, NfcRecordKind.Wifi, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(record.Type, WifiWscMimeType, StringComparison.OrdinalIgnoreCase))
            {
                var auth = record.WifiAuthType ?? (record.WifiHasPassword ? NfcWifiAuthType.Wpa2Wpa3 : NfcWifiAuthType.Open);
                var wifi = new NfcWifiConfig(
                    record.Value,
                    record.WifiHasPassword ? "********" : string.Empty,
                    auth);
                return new NfcDetectedScenario(
                    NfcTagScenarioKind.Wifi,
                    PrimaryDetail: record.Value,
                    SecondaryDetail: record.WifiHasPassword ? "••••••••" : string.Empty,
                    WifiConfig: wifi);
            }

            if (string.Equals(record.Kind, NfcRecordKind.Text, StringComparison.OrdinalIgnoreCase) &&
                TryParseWifiQrText(record.Value, out var qrWifi))
            {
                var hasPwd = !string.IsNullOrEmpty(qrWifi.Password);
                var maskedWifi = qrWifi with { Password = hasPwd ? "********" : string.Empty };
                return new NfcDetectedScenario(
                    NfcTagScenarioKind.Wifi,
                    PrimaryDetail: qrWifi.Ssid,
                    SecondaryDetail: hasPwd ? "••••••••" : string.Empty,
                    WifiConfig: maskedWifi);
            }
        }

        // 3. vCard contact card.
        foreach (var record in records)
        {
            if (string.Equals(record.Kind, NfcRecordKind.VCard, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(record.Type, VCardMimeType, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(record.Type, LegacyVCardMimeType, StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseVCard(record.Value, out var contact))
                {
                    var details = new List<string>();
                    if (!string.IsNullOrWhiteSpace(contact.Phone))
                    {
                        details.Add(contact.Phone);
                    }

                    if (!string.IsNullOrWhiteSpace(contact.Email))
                    {
                        details.Add(contact.Email);
                    }

                    if (!string.IsNullOrWhiteSpace(contact.Website))
                    {
                        details.Add(contact.Website);
                    }

                    return new NfcDetectedScenario(
                        NfcTagScenarioKind.ContactCard,
                        PrimaryDetail: contact.Name,
                        SecondaryDetail: string.Join(" · ", details),
                        Contact: contact);
                }
            }
        }

        // 4. URI records.
        foreach (var record in records)
        {
            if (!string.Equals(record.Kind, NfcRecordKind.Uri, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = record.Value?.Trim() ?? string.Empty;
            if (value.StartsWith("tel:", StringComparison.OrdinalIgnoreCase))
            {
                var phone = value[4..].Trim();
                return new NfcDetectedScenario(
                    NfcTagScenarioKind.PhoneCall,
                    PrimaryDetail: phone,
                    Contact: new NfcVCardContact(string.Empty, Phone: phone));
            }

            if (value.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
            {
                var email = value[7..].Trim();
                return new NfcDetectedScenario(
                    NfcTagScenarioKind.Email,
                    PrimaryDetail: email,
                    Contact: new NfcVCardContact(string.Empty, Email: email));
            }

            if (value.StartsWith("sms:", StringComparison.OrdinalIgnoreCase))
            {
                var parts = value[4..].Split('?', 2);
                var body = parts.Length == 2
                    ? parts[1].Split('&').FirstOrDefault(p => p.StartsWith("body=", StringComparison.OrdinalIgnoreCase))
                    : null;
                return new NfcDetectedScenario(NfcTagScenarioKind.Sms, parts[0].Trim(),
                    body is null ? string.Empty : Uri.UnescapeDataString(body[5..]));
            }

            if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            {
                return new NfcDetectedScenario(NfcTagScenarioKind.WebUrl, value);
            }

            if (IsCustomUri(value))
            {
                return new NfcDetectedScenario(NfcTagScenarioKind.CustomUri, value);
            }
        }

        // 5. Plain Text note.
        foreach (var record in records)
        {
            if (string.Equals(record.Kind, NfcRecordKind.Text, StringComparison.OrdinalIgnoreCase))
            {
                return new NfcDetectedScenario(NfcTagScenarioKind.TextNote, PrimaryDetail: record.Value);
            }
        }

        // 6. Fallback custom/vendor data.
        var first = records[0];
        var fallback = !string.IsNullOrWhiteSpace(first.Type) ? first.Type : first.Value;
        return new NfcDetectedScenario(NfcTagScenarioKind.CustomData, PrimaryDetail: fallback);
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
                    trimmed.StartsWith(candidate, StringComparison.Ordinal))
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

        return MeasureRecordType5Size(ccLength, "U", payloadLength); // Both U and T use one type byte.
    }

    private static byte[] EncodeSingleRecord(byte tnf, string type, byte[] payload)
    {
        var typeBytes = Encoding.ASCII.GetBytes(type);
        var shortRecord = payload.Length <= 0xFF;
        var header = (byte)(0x80 | 0x40 | (shortRecord ? 0x10 : 0x00) | tnf);
        var record = new byte[(shortRecord ? 3 : 6) + typeBytes.Length + payload.Length];
        var offset = 0;
        record[offset++] = header;
        record[offset++] = (byte)typeBytes.Length;
        if (shortRecord)
        {
            record[offset++] = (byte)payload.Length;
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(record.AsSpan(offset, 4), (uint)payload.Length);
            offset += 4;
        }

        Buffer.BlockCopy(typeBytes, 0, record, offset, typeBytes.Length);
        offset += typeBytes.Length;
        Buffer.BlockCopy(payload, 0, record, offset, payload.Length);
        return record;
    }

    private static int MeasureRecordType5Size(int ccLength, string type, int payloadLength)
    {
        var typeLength = Encoding.ASCII.GetByteCount(type);
        var recordHeaderLength = (payloadLength <= 0xFF ? 3 : 6) + typeLength;
        var ndefLength = recordHeaderLength + payloadLength;
        var tlvHeaderLength = ndefLength < 0xFF ? 2 : 4;
        return ccLength + tlvHeaderLength + ndefLength + 1; // + 0xFE terminator
    }

    private static void AppendWscTlv(List<byte> buffer, ushort attrType, ReadOnlySpan<byte> value)
    {
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(header[..2], attrType);
        BinaryPrimitives.WriteUInt16BigEndian(header.Slice(2, 2), (ushort)value.Length);
        for (var i = 0; i < 4; i++)
        {
            buffer.Add(header[i]);
        }

        for (var i = 0; i < value.Length; i++)
        {
            buffer.Add(value[i]);
        }
    }

    private static void AppendWscTlvUInt16(List<byte> buffer, ushort attrType, ushort value)
    {
        Span<byte> valueBytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(valueBytes, value);
        AppendWscTlv(buffer, attrType, valueBytes);
    }

    private static NfcWifiAuthType ResolveWifiAuthType(ushort? authType, ushort? encType, bool hasPassword)
    {
        if (encType == WscEncWep || authType == WscAuthShared)
        {
            return NfcWifiAuthType.Wep;
        }

        if (authType is ushort auth)
        {
            if ((auth & WscAuthWpa2Personal) != 0 || (auth & WscAuthWpa3Sae) != 0)
            {
                return NfcWifiAuthType.Wpa2Wpa3;
            }

            if ((auth & WscAuthWpaPersonal) != 0)
            {
                return NfcWifiAuthType.Wpa;
            }

            if (auth == WscAuthOpen)
            {
                return NfcWifiAuthType.Open;
            }
        }

        return hasPassword ? NfcWifiAuthType.Wpa2Wpa3 : NfcWifiAuthType.Open;
    }

    private static string EscapeVCardValue(string value)
    {
        return value
            .Replace("\\", "\\\\")
            .Replace(";", "\\;")
            .Replace(",", "\\,")
            .Replace("\r\n", "\\n")
            .Replace("\n", "\\n")
            .Replace("\r", string.Empty);
    }

    private static string UnescapeVCardValue(string value)
    {
        if (string.IsNullOrEmpty(value) || !value.Contains('\\'))
        {
            return value;
        }

        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                var next = value[++i];
                sb.Append(next is 'n' or 'N' ? '\n' : next);
            }
            else
            {
                sb.Append(value[i]);
            }
        }

        return sb.ToString();
    }

    private static bool IsXiaomiShareRecord(NfcParsedRecord record)
    {
        if (record.Kind == NfcRecordKind.AndroidApp || (record.Tnf == 4 && record.Type == AndroidAppType))
        {
            return record.Value.Equals("com.xiaomi.mi_connect_service", StringComparison.OrdinalIgnoreCase);
        }

        return record.Type.Contains("com.xiaomi.mi_connect_service", StringComparison.OrdinalIgnoreCase) ||
            (record.Type.Contains("xiaomi", StringComparison.OrdinalIgnoreCase) &&
             record.Value.Contains("mi_connect", StringComparison.OrdinalIgnoreCase));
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

        if (tnf == 4 && typeText == AndroidAppType)
        {
            return new NfcParsedRecord
            {
                Kind = NfcRecordKind.AndroidApp,
                Tnf = tnf,
                Type = typeText,
                Value = Encoding.UTF8.GetString(payload),
                PayloadLength = payload.Length,
                PreviewHex = previewHex
            };
        }

        if (tnf == 2 && typeText.Equals(WifiWscMimeType, StringComparison.OrdinalIgnoreCase) && !payload.IsEmpty)
        {
            if (TryParseWscPayload(payload, out var wifi))
            {
                return new NfcParsedRecord
                {
                    Kind = NfcRecordKind.Wifi,
                    Tnf = tnf,
                    Type = typeText,
                    Value = wifi.Ssid,
                    PayloadLength = payload.Length,
                    PreviewHex = string.Empty,
                    WifiAuthType = wifi.AuthType,
                    WifiHasPassword = !string.IsNullOrEmpty(wifi.Password)
                };
            }
        }

        if (tnf == 2 &&
            (typeText.Equals(VCardMimeType, StringComparison.OrdinalIgnoreCase) ||
             typeText.Equals(LegacyVCardMimeType, StringComparison.OrdinalIgnoreCase)) &&
            !payload.IsEmpty)
        {
            return new NfcParsedRecord
            {
                Kind = NfcRecordKind.VCard,
                Tnf = tnf,
                Type = typeText,
                Value = Encoding.UTF8.GetString(payload),
                PayloadLength = payload.Length,
                PreviewHex = previewHex
            };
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
            return ResourceStringService.GetString("Nfc.Summary.Empty", "Blank tag");
        }

        var first = parsed.Records[0];
        var label = first.Kind switch
        {
            NfcRecordKind.AndroidApp or NfcRecordKind.Uri => first.Value,
            NfcRecordKind.Text => string.IsNullOrEmpty(first.Language)
                ? first.Value
                : $"[{first.Language}] {first.Value}",
            NfcRecordKind.Wifi => $"Wi-Fi: {first.Value}",
            NfcRecordKind.VCard => TryParseVCard(first.Value, out var vc) && !string.IsNullOrWhiteSpace(vc.Name)
                ? $"vCard: {vc.Name}"
                : "vCard",
            _ => string.IsNullOrWhiteSpace(first.Type)
                ? $"TNF={first.Tnf} ({first.PayloadLength} B)"
                : $"{first.Type} ({first.PayloadLength} B)"
        };

        return parsed.Records.Count > 1
            ? $"{label} (+{parsed.Records.Count - 1})"
            : label;
    }
}
