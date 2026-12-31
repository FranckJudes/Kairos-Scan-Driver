using OpenScan.Backends.Escl;
using OpenScan.Backends.Sane;
using OpenScan.Backends.Wia;
using OpenScan.Contracts;

namespace OpenScan.Tests;

/// <summary>Le format de page demandé doit atteindre le pilote, sinon un A4 est coupé au format Letter.</summary>
public class PageSizeTests
{
    // Forme de "scanimage --help" du backend fujitsu : la borne de -y suit --page-height
    private const string Fi7030Geometry = """
          Geometry:
            -l 0..215.872mm (in steps of 0.0211639) [0]
            -t 0..279.364mm (in steps of 0.0211639) [0]
            -x 0..215.872mm (in steps of 0.0211639) [215.872]
            -y 0..279.364mm (in steps of 0.0211639) [279.364]
            --page-width 0..221.121mm (in steps of 0.0211639) [215.872]
            --page-height 0..876.695mm (in steps of 0.0211639) [279.364]
            --ald[=(yes|no)] [no]
        """;

    [Fact]
    public void Sane_A4_SetsPageThenScanArea()
    {
        var arguments = SanePageGeometry.BuildArguments(SaneOptionsParser.Parse(Fi7030Geometry), "a4", isAdf: true);

        Assert.Equal(["--page-width=210", "--page-height=297", "-x", "210", "-y", "297"], arguments);
    }

    [Theory]
    [InlineData("auto")]
    [InlineData(null)]
    public void Sane_AutomaticSize_IsTallEnoughForA4(string? pageSize)
    {
        var arguments = SanePageGeometry.BuildArguments(SaneOptionsParser.Parse(Fi7030Geometry), pageSize, isAdf: true);

        Assert.Contains("--page-height=297", arguments);
        Assert.Contains("--ald=yes", arguments);
    }

    [Fact]
    public void Sane_FlatbedWithoutPageOptions_NeverExceedsTheGlass()
    {
        var options = SaneOptionsParser.Parse("""
              -x 0..216mm (in steps of 0.1) [216]
              -y 0..297.18mm (in steps of 0.1) [279.4]
            """);

        Assert.Equal(["-x", "216", "-y", "297.1"], SanePageGeometry.BuildArguments(options, "a3", isAdf: false));
    }

    [Fact]
    public void Sane_DriverWithoutGeometry_AddsNothing()
    {
        var options = SaneOptionsParser.Parse("    --resolution 300dpi [300]");

        Assert.Empty(SanePageGeometry.BuildArguments(options, "a4", isAdf: false));
    }

    [Theory]
    [InlineData("a4", 0)]
    [InlineData("A4", 0)]
    [InlineData("letter", 1)]
    [InlineData("auto", 100)]
    [InlineData(null, 100)]
    public void Wia_PageSize(string? pageSize, int expected) =>
        Assert.Equal(expected, WiaCapabilityMapper.ResolvePageSize(pageSize));

    [Theory]
    [InlineData("a4", true)]
    [InlineData("auto", false)]
    public void Escl_ScanRegionOnlyForExplicitSize(string pageSize, bool expected)
    {
        var configuration = new EffectiveConfiguration
        {
            Effective = new Dictionary<string, object?> { ["source"] = "adf", ["page_size"] = pageSize }
        };

        var xml = EsclScanSettingsBuilder.BuildXml(EsclScanSettingsBuilder.ExtractParameters(configuration));

        Assert.Equal(expected, xml.Contains("ScanRegion"));
        Assert.Equal(expected, xml.Contains(">3508<"));
    }
}
