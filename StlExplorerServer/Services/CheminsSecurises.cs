namespace StlExplorerServer.Services;

/// <summary>Contrôle les chemins construits à partir d'une entrée client.</summary>
public static class CheminsSecurises
{
    /// <summary>Mode de comparaison des chemins : insensible à la casse sous Windows uniquement.</summary>
    private static StringComparison Comparaison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Combine une racine et un chemin relatif sans permettre d'en sortir.</summary>
    /// <returns>Le chemin absolu, ou <c>null</c> s'il est refusé.</returns>
    public static string? Combiner(string racine, string? relatif)
    {
        if (string.IsNullOrWhiteSpace(relatif)) return null;
        var segments = relatif.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || !segments.All(EstSegmentValide)) return null;
        var complet = Path.GetFullPath(Path.Combine(racine, Path.Combine(segments)));
        return EstSous(racine, complet) ? complet : null;
    }

    /// <summary>Indique si un nom désigne un seul niveau, sans séparateur.</summary>
    public static bool EstNomSimple(string? nom) =>
        !string.IsNullOrWhiteSpace(nom) && nom.IndexOfAny(['/', '\\']) < 0 && EstSegmentValide(nom);

    /// <summary>Indique si un chemin absolu est la racine ou se trouve dessous.</summary>
    public static bool EstSous(string racine, string? chemin)
    {
        if (string.IsNullOrWhiteSpace(chemin) || chemin.Contains('\0') || !Path.IsPathFullyQualified(chemin))
            return false;
        var baseNormalisee = Path.TrimEndingDirectorySeparator(Path.GetFullPath(racine));
        var cible = Path.TrimEndingDirectorySeparator(Path.GetFullPath(chemin));
        var prefixe = Path.EndsInDirectorySeparator(baseNormalisee)
            ? baseNormalisee
            : baseNormalisee + Path.DirectorySeparatorChar;
        return cible.Equals(baseNormalisee, Comparaison) || cible.StartsWith(prefixe, Comparaison);
    }

    /// <summary>
    /// Renvoie les bases autorisées par la configuration, sans les entrées vides ; <c>/data</c> à défaut.
    /// </summary>
    public static string[] BasesAutorisees(IConfiguration configuration)
    {
        var bases = configuration.GetSection("Securite:RacinesAutorisees").Get<string[]>()?
            .Where(b => !string.IsNullOrWhiteSpace(b))
            .ToArray();
        return bases is { Length: > 0 } ? bases : ["/data"];
    }

    /// <summary>Indique si un chemin se trouve dans une des bases autorisées par la configuration.</summary>
    public static bool EstAutorise(IConfiguration configuration, string? chemin) =>
        BasesAutorisees(configuration).Any(b => EstSous(b, chemin));

    /// <summary>
    /// Indique si un dossier peut servir de racine à scanner : strictement sous une base autorisée,
    /// la base elle-même étant refusée (le scan lirait l'arborescence un niveau trop haut).
    /// </summary>
    public static bool EstRacineAutorisee(IConfiguration configuration, string? chemin) =>
        BasesAutorisees(configuration).Any(b => EstSous(b, chemin) && !EstSous(chemin!, Path.GetFullPath(b)));

    /// <summary>Indique si un segment de chemin est acceptable : ni remontée, ni caractère interdit.</summary>
    private static bool EstSegmentValide(string segment) =>
        segment != "." && segment != ".." && !segment.Contains('\0')
        && !(OperatingSystem.IsWindows() && segment.Contains(':'));
}
