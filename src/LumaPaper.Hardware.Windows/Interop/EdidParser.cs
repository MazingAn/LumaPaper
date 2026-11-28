using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace LumaPaper.Hardware.Windows.Interop;

public sealed record EdidInfo
{
    public string ManufacturerCode { get; init; } = "UNK";
    public string ProductCode { get; init; } = "0000";
    public string ModelName { get; init; } = "Generic Monitor";
    public string SerialNumberHash { get; init; } = string.Empty;
    public double? NativeGamma { get; init; }
    public int MaxHorizontalCm { get; init; }
    public int MaxVerticalCm { get; init; }
    public int ExtensionBlockCount { get; init; }
    public bool IsHdrCapable { get; init; }
    public int MaxLuminanceNits { get; init; }
    public string? RegistryDeviceKey { get; init; }
}

public static class EdidParser
{
    private const string DisplayEnumKeyPath = @"SYSTEM\CurrentControlSet\Enum\DISPLAY";

    /// <summary>
    /// Reads and parses EDID from HKLM\SYSTEM\CurrentControlSet\Enum\DISPLAY for a given monitor device path.
    /// Falls back to enumerating all display entries if no exact device path match is found.
    /// </summary>
    public static EdidInfo? TryReadForDevicePath(string? monitorDevicePath)
    {
        var (targetHardwareId, targetInstanceId) = ExtractDeviceIdsFromPath(monitorDevicePath);

        try
        {
            using var displayRoot = Registry.LocalMachine.OpenSubKey(DisplayEnumKeyPath);
            if (displayRoot is null)
            {
                return null;
            }

            if (!string.IsNullOrEmpty(targetHardwareId))
            {
                using var hwKey = displayRoot.OpenSubKey(targetHardwareId);
                if (hwKey is not null)
                {
                    if (!string.IsNullOrEmpty(targetInstanceId))
                    {
                        using var instKey = hwKey.OpenSubKey(targetInstanceId);
                        var info = TryReadInstanceKey(instKey, $"{targetHardwareId}\\{targetInstanceId}");
                        if (info is not null)
                        {
                            return info;
                        }
                    }

                    foreach (string instName in hwKey.GetSubKeyNames())
                    {
                        using var instKey = hwKey.OpenSubKey(instName);
                        var info = TryReadInstanceKey(instKey, $"{targetHardwareId}\\{instName}");
                        if (info is not null)
                        {
                            return info;
                        }
                    }
                }
            }
        }
        catch
        {
            // Registry access may fail in restricted environments; return null gracefully.
        }

        return null;
    }

    /// <summary>
    /// Enumerates all valid EDID entries found under HKLM\SYSTEM\CurrentControlSet\Enum\DISPLAY.
    /// </summary>
    public static IReadOnlyList<EdidInfo> ReadAllFromRegistry()
    {
        var results = new List<EdidInfo>();

        try
        {
            using var displayRoot = Registry.LocalMachine.OpenSubKey(DisplayEnumKeyPath);
            if (displayRoot is null)
            {
                return results;
            }

            foreach (string hwId in displayRoot.GetSubKeyNames())
            {
                using var hwKey = displayRoot.OpenSubKey(hwId);
                if (hwKey is null)
                {
                    continue;
                }

                foreach (string instName in hwKey.GetSubKeyNames())
                {
                    using var instKey = hwKey.OpenSubKey(instName);
                    var info = TryReadInstanceKey(instKey, $"{hwId}\\{instName}");
                    if (info is not null)
                    {
                        results.Add(info);
                    }
                }
            }
        }
        catch
        {
            // Ignore registry enumeration errors.
        }

        return results;
    }

    /// <summary>
    /// Parses a raw EDID byte buffer (128-byte base block + optional 128-byte extension blocks).
    /// </summary>
    public static EdidInfo? Parse(ReadOnlySpan<byte> edid, string? registryDeviceKey = null)
    {
        if (edid.Length < 128)
        {
            return null;
        }

        // Verify EDID 1.x header: 00 FF FF FF FF FF FF 00
        if (edid[0] != 0x00 || edid[1] != 0xFF || edid[2] != 0xFF || edid[3] != 0xFF ||
            edid[4] != 0xFF || edid[5] != 0xFF || edid[6] != 0xFF || edid[7] != 0x00)
        {
            return null;
        }

        string manufacturer = DecodeManufacturer(edid[8], edid[9]);
        ushort productNum = (ushort)(edid[10] | (edid[11] << 8));
        string productCode = productNum.ToString("X4");
        uint numericSerial = (uint)(edid[12] | (edid[13] << 8) | (edid[14] << 16) | (edid[15] << 24));

        int maxH = edid[21];
        int maxV = edid[22];
        double? nativeGamma = edid[23] == 0xFF ? null : Math.Round((edid[23] + 100) / 100.0, 2);

        string modelName = $"{manufacturer} {productCode}";
        string serialString = string.Empty;

        // Parse 4 18-byte detailed timing / monitor descriptor blocks (offsets 54, 72, 90, 108)
        for (int offset = 54; offset <= 108; offset += 18)
        {
            if (edid[offset] == 0x00 && edid[offset + 1] == 0x00 && edid[offset + 2] == 0x00)
            {
                byte tag = edid[offset + 3];
                if (tag == 0xFC) // Monitor Name
                {
                    string parsedName = DecodeDescriptorAscii(edid.Slice(offset + 5, 13));
                    if (!string.IsNullOrWhiteSpace(parsedName))
                    {
                        modelName = parsedName;
                    }
                }
                else if (tag == 0xFF) // Monitor Serial Number
                {
                    serialString = DecodeDescriptorAscii(edid.Slice(offset + 5, 13));
                }
            }
        }

        string serialSource = !string.IsNullOrEmpty(serialString)
            ? $"{manufacturer}-{productCode}-{serialString}"
            : $"{manufacturer}-{productCode}-{numericSerial:X8}";
        string serialHash = string.IsNullOrEmpty(serialString) && numericSerial is 0 or uint.MaxValue
            ? string.Empty : ComputeShortHash(serialSource);

        int extensionCount = edid[126];
        bool isHdrCapable = false;
        int maxLuminanceNits = 0;

        for (int ext = 0; ext < extensionCount; ext++)
        {
            int extOffset = 128 * (ext + 1);
            if (extOffset + 128 > edid.Length)
            {
                break;
            }

            ParseExtensionBlock(edid.Slice(extOffset, 128), ref isHdrCapable, ref maxLuminanceNits);
        }

        return new EdidInfo
        {
            ManufacturerCode = manufacturer,
            ProductCode = productCode,
            ModelName = modelName,
            SerialNumberHash = serialHash,
            NativeGamma = nativeGamma,
            MaxHorizontalCm = maxH,
            MaxVerticalCm = maxV,
            ExtensionBlockCount = extensionCount,
            IsHdrCapable = isHdrCapable,
            MaxLuminanceNits = maxLuminanceNits,
            RegistryDeviceKey = registryDeviceKey
        };
    }

    private static EdidInfo? TryReadInstanceKey(RegistryKey? instKey, string deviceKeyLabel)
    {
        if (instKey is null)
        {
            return null;
        }

        using var devParams = instKey.OpenSubKey("Device Parameters");
        if (devParams?.GetValue("EDID") is byte[] edidBytes && edidBytes.Length >= 128)
        {
            return Parse(edidBytes, deviceKeyLabel);
        }

        return null;
    }

    private static (string? HardwareId, string? InstanceId) ExtractDeviceIdsFromPath(string? devicePath)
    {
        if (string.IsNullOrWhiteSpace(devicePath))
        {
            return (null, null);
        }

        // Typical path: \\?\DISPLAY#DELA07A#5&1234567&0&UID4352#{guid}
        string[] parts = devicePath.Split('#', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 3)
        {
            return (parts[1], parts[2]);
        }

        return parts.Length == 2 ? (parts[1], null) : (null, null);
    }

    private static string DecodeManufacturer(byte b1, byte b2)
    {
        int packed = (b1 << 8) | b2;
        char c1 = (char)('A' + ((packed >> 10) & 0x1F) - 1);
        char c2 = (char)('A' + ((packed >> 5) & 0x1F) - 1);
        char c3 = (char)('A' + (packed & 0x1F) - 1);

        return (c1 is >= 'A' and <= 'Z' && c2 is >= 'A' and <= 'Z' && c3 is >= 'A' and <= 'Z')
            ? new string([c1, c2, c3])
            : "UNK";
    }

    private static string DecodeDescriptorAscii(ReadOnlySpan<byte> bytes)
    {
        int len = bytes.IndexOf((byte)0x0A);
        if (len < 0)
        {
            len = bytes.Length;
        }

        return Encoding.ASCII.GetString(bytes[..len]).Trim();
    }

    private static string ComputeShortHash(string input)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }

    private static void ParseExtensionBlock(ReadOnlySpan<byte> block, ref bool isHdrCapable, ref int maxLuminanceNits)
    {
        // CTA-861 Extension Block tag = 0x02
        if (block[0] != 0x02)
        {
            return;
        }

        int dtdStart = block[2];
        if (dtdStart <= 4 || dtdStart > 127)
        {
            return;
        }

        int pos = 4;
        while (pos < dtdStart)
        {
            byte header = block[pos];
            int tagCode = (header >> 5) & 0x07;
            int length = header & 0x1F;

            if (pos + 1 + length > dtdStart)
            {
                break;
            }

            // Extended Tag Block (tagCode == 7) with Extended Tag 0x06 = HDR Static Metadata Data Block
            if (tagCode == 7 && length >= 2 && block[pos + 1] == 0x06)
            {
                byte eotf = block[pos + 2];
                // Bit 2 = SMPTE ST 2084 (PQ), Bit 3 = HLG
                if ((eotf & 0x0C) != 0)
                {
                    isHdrCapable = true;
                }

                // Desired Content Max Luminance (byte pos + 4) if present
                if (length >= 4 && block[pos + 4] > 0)
                {
                    double cv = block[pos + 4];
                    double nits = 50.0 * Math.Pow(2.0, cv / 32.0);
                    maxLuminanceNits = (int)Math.Round(nits);
                }
            }

            pos += 1 + length;
        }
    }
}
