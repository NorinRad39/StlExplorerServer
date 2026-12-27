using System.IO.Enumeration;

namespace StlExplorerServer.Services;

/// <summary>Écarte des listes les dossiers et fichiers techniques ou cachés, sans toucher au disque.</summary>
public static class FiltreElementsMasques
{
    private const FileAttributes AttributsMasques = FileAttributes.Hidden | FileAttributes.System;

    private static readonly HashSet<string> NomsReserves = new(StringComparer.OrdinalIgnoreCase)
        { "#recycle", "#snapshot", "$RECYCLE.BIN", "System Volume Information", "__MACOSX", "Thumbs.db", "desktop.ini" };

    /// <summary>Indique si un nom désigne un élément technique : préfixe « . » ou « @ », ou nom système réservé.</summary>
    /// <param name="nom">Nom seul du dossier ou du fichier, sans chemin.</param>
    /// <returns>Vrai si l'élément doit être écarté des listes.</returns>
    public static bool EstNomMasque(string nom) => nom.StartsWith('.') || nom.StartsWith('@') || NomsReserves.Contains(nom);

    /// <summary>Indique si un dossier ou un fichier du disque peut apparaître dans les listes.</summary>
    /// <param name="element">Élément à examiner. La racine configurée ne doit pas être passée ici.</param>
    /// <returns>Vrai si le nom n'est pas masqué et que l'élément n'est ni caché ni système.</returns>
    public static bool EstVisible(FileSystemInfo element) => !EstNomMasque(element.Name) && (element.Attributes & AttributsMasques) == 0;

    /// <summary>
    /// Indique si l'un des segments d'un chemin relatif est masqué.
    /// Les segments « . » et « .. » (entrées d'archive telles que ./x.stl) restent visibles.
    /// </summary>
    /// <param name="relatif">Chemin relatif, séparé par « / » ou « \ ».</param>
    /// <returns>Vrai si au moins un segment est masqué.</returns>
    public static bool EstCheminRelatifMasque(string relatif) => relatif.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
        .Any(segment => segment is not ("." or "..") && EstNomMasque(segment));

    /// <summary>Énumère les fichiers d'un dossier et de ses sous-dossiers, sans entrer dans les éléments masqués.</summary>
    /// <param name="dossier">Dossier de départ, qui n'est pas lui-même soumis au filtre.</param>
    /// <returns>Chemins complets des fichiers visibles.</returns>
    public static IEnumerable<string> EnumererFichiersVisibles(string dossier) =>
        new FileSystemEnumerable<string>(dossier, (ref FileSystemEntry e) => e.ToFullPath(),
            new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false })
        {
            ShouldIncludePredicate = (ref FileSystemEntry e) => !e.IsDirectory && EstEntreeVisible(ref e),
            ShouldRecursePredicate = (ref FileSystemEntry e) => EstEntreeVisible(ref e)
        };

    private static bool EstEntreeVisible(ref FileSystemEntry e) => !EstNomMasque(e.FileName.ToString()) && (e.Attributes & AttributsMasques) == 0;
}
