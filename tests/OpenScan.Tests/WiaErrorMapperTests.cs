using OpenScan.Backends.Wia;
using OpenScan.Contracts;

namespace OpenScan.Tests;

public class WiaErrorMapperTests
{
    // Valeurs HRESULT de la documentation Microsoft « WIA Error Codes »
    [Theory]
    [InlineData(0x80210002, ErrorCode.PaperJam)]
    [InlineData(0x80210004, ErrorCode.PaperJam)]
    [InlineData(0x80210005, ErrorCode.ScannerDisconnected)]
    [InlineData(0x80210006, ErrorCode.ScannerBusy)]
    [InlineData(0x8021000A, ErrorCode.DriverError)]
    [InlineData(0x8021000D, ErrorCode.ScannerBusy)]
    [InlineData(0x80210015, ErrorCode.ScannerDisconnected)]
    [InlineData(0x80210020, ErrorCode.MultiFeed)]
    [InlineData(0x80004005, ErrorCode.AcquisitionError)]
    public void MapErrorCode_suit_les_codes_de_Windows(uint hResult, ErrorCode expected) =>
        Assert.Equal(expected, WiaErrorMapper.MapErrorCode(unchecked((int)hResult)));

    [Fact]
    public void Chargeur_vide_termine_la_numerisation() =>
        Assert.True(WiaErrorMapper.IsFeederEmpty(unchecked((int)0x80210003)));

    [Fact]
    public void Describe_garde_le_code_quand_l_erreur_est_inconnue() =>
        Assert.Contains("0x80004005", WiaErrorMapper.Describe(unchecked((int)0x80004005), "échec"));
}
