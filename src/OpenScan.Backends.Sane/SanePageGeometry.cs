using System.Globalization;

namespace OpenScan.Backends.Sane;

/// <summary>
/// Arguments scanimage qui fixent la zone numérisée. Sans eux, le pilote garde sa zone par défaut,
/// souvent au format Letter : une page A4 (18 mm plus longue) perd alors son pied de page.
/// </summary>
public static class SanePageGeometry
{
    // "auto" ou format inconnu : assez large pour Letter et assez haut pour A4
    private static readonly (double Width, double Height) Automatic = (215.9, 297);

    private static readonly Dictionary<string, (double Width, double Height)> Sizes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["a3"] = (297, 420),
        ["a4"] = (210, 297),
        ["a5"] = (148, 210),
        ["b4"] = (250, 353),
        ["b6"] = (125, 176),
        ["letter"] = (215.9, 279.4),
        ["legal"] = (215.9, 355.6),
        ["ledger"] = (279.4, 431.8),
        ["executive"] = (184.15, 266.7),
    };

    public static IReadOnlyList<string> BuildArguments(SaneDeviceOptions options, string? pageSize, bool isAdf)
    {
        var size = pageSize is not null && Sizes.TryGetValue(pageSize, out var known) ? known : Automatic;
        var arguments = new List<string>();

        // L'ordre compte : --page-width/--page-height bornent ensuite -x et -y
        if (options.MaxPageWidthMm is { } maxPageWidth)
        {
            arguments.Add($"--page-width={Mm(Math.Min(size.Width, maxPageWidth))}");
        }

        if (options.MaxPageHeightMm is { } maxPageHeight)
        {
            arguments.Add($"--page-height={Mm(Math.Min(size.Height, maxPageHeight))}");
        }

        // Quand le pilote a --page-width, la borne de -x affichée dépend du format par défaut
        if ((options.MaxPageWidthMm ?? options.MaxScanWidthMm) is { } maxWidth && options.MaxScanWidthMm is not null)
        {
            arguments.AddRange(["-x", Mm(Math.Min(size.Width, maxWidth))]);
        }

        if ((options.MaxPageHeightMm ?? options.MaxScanHeightMm) is { } maxHeight && options.MaxScanHeightMm is not null)
        {
            arguments.AddRange(["-y", Mm(Math.Min(size.Height, maxHeight))]);
        }

        // Détection de la longueur réelle de la feuille, quand le chargeur la propose
        if (isAdf && options.SupportsAutoLength && (pageSize is null || !Sizes.ContainsKey(pageSize)))
        {
            arguments.Add("--ald=yes");
        }

        return arguments;
    }

    // Arrondi vers le bas : dépasser le maximum du pilote, même d'un centième, est refusé
    private static string Mm(double value) =>
        (Math.Floor(value * 10) / 10).ToString("0.#", CultureInfo.InvariantCulture);
}
