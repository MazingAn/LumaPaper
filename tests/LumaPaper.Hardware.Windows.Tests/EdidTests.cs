using LumaPaper.Hardware.Windows.Interop;
using Xunit;

namespace LumaPaper.Hardware.Windows.Tests;

public class EdidTests
{
    [Fact]
    public void CorruptIdentityIsDiscardedAndCorruptHdrExtensionCannotAdvertiseHdr()
    {
        byte[] edid = new byte[256];
        edid.AsSpan(1, 6).Fill(0xff);
        edid[8] = 0x06;
        edid[9] = 0xb3;
        edid[23] = 120;
        edid[126] = 1;
        edid[128] = 2;
        edid[130] = 9;
        edid[132] = 0xe4;
        edid[133] = 6;
        edid[134] = 4;
        edid[136] = 96;
        FixChecksum(edid, 0);
        FixChecksum(edid, 128);
        var valid = Assert.IsType<EdidInfo>(EdidParser.Parse(edid));
        Assert.True(valid.IsHdrCapable);
        Assert.Equal(400, valid.MaxLuminanceNits);
        Assert.Equal(2.2, valid.NativeGamma);
        Assert.Empty(valid.SerialNumberHash);

        edid[136]++;
        var invalidExtension = Assert.IsType<EdidInfo>(EdidParser.Parse(edid));
        Assert.False(invalidExtension.IsHdrCapable);
        Assert.Equal(0, invalidExtension.MaxLuminanceNits);
        edid[8]++;
        Assert.Null(EdidParser.Parse(edid));
    }

    private static void FixChecksum(byte[] edid, int offset)
    {
        int sum = 0;
        for (int i = offset; i < offset + 127; i++) sum += edid[i];
        edid[offset + 127] = unchecked((byte)-sum);
    }
}
