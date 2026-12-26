using System.Diagnostics;
using System.IO.Compression;
using SharpCompress.Archives;

namespace StlExplorerServer.Services.Preparation;

/// <summary>Maillage indexé, entre la lecture du STL et l'encodage.</summary>
/// <param name="Positions">Trois flottants par sommet.</param>
/// <param name="Indices">Trois index par triangle.</param>
/// <param name="NombreSommets">Nombre de sommets distincts.</param>
internal sealed record MaillageIndexe(float[] Positions, uint[] Indices, int NombreSommets);

/// <summary>Conversion d'un STL en GLB compressé, exécutée dans un processus séparé.</summary>
internal static class ConvertisseurModele
{
    /// <summary>Code de sortie d'une conversion réussie.</summary>
    public const int CodeReussi = 0;

    /// <summary>Code de sortie d'une conversion en échec.</summary>
    public const int CodeEchec = 2;

    /// <summary>Code de sortie d'une source trop petite ou trop grosse pour être préparée.</summary>
    public const int CodeInutile = 3;

    /// <summary>Taille du STL en dessous de laquelle la préparation n'apporte rien.</summary>
    public const long TailleMinimale = 5 * 1024 * 1024;

    /// <summary>Taille maximale d'une entrée d'archive à extraire.</summary>
    private const long TailleEntreeMaximale = 2L * 1024 * 1024 * 1024;

    /// <summary>Suffixe ajouté à la destination pour nommer la version allégée.</summary>
    public const string SuffixeAllege = ".allege";

    /// <summary>Suffixe d'un GLB en cours d'écriture, renommé une fois complet.</summary>
    public const string SuffixePartiel = ".partiel";

    /// <summary>Nombre de triangles visé pour la version allégée.</summary>
    private const int TrianglesCibleAllege = 300_000;

    /// <summary>Nombre de triangles au-delà duquel une version allégée est produite.</summary>
    private const int SeuilDecimationTriangles = 600_000;

    /// <summary>Nombre maximal de triangles accepté pour la version allégée.</summary>
    private const int TrianglesMaximumAllege = 450_000;

    /// <summary>Nombre minimal de triangles accepté pour la version allégée.</summary>
    private const int TrianglesMinimumAllege = 1_000;

    /// <summary>Option de meshoptimizer qui autorise la suppression des petites pièces détachées.</summary>
    private const uint OptionElagage = 1 << 3;

    /// <summary>Exécute la commande <c>--preparer source destination [entrée]</c>.</summary>
    /// <param name="args">Arguments du programme, <c>--preparer</c> compris.</param>
    /// <returns>Le code de sortie du processus.</returns>
    public static int Executer(string[] args)
    {
        if (args.Length is not (3 or 4))
        {
            Console.Error.WriteLine("Usage : --preparer <source> <destination> [entrée]");
            return CodeEchec;
        }

        var source = args[1];
        var destination = args[2];
        var entree = args.Length == 4 ? args[3] : null;
        var extraction = destination + ".src";

        try
        {
            var chronometre = Stopwatch.StartNew();
            var stl = source;
            if (entree != null)
            {
                if (!Extraire(source, entree, extraction)) return CodeInutile;
                stl = extraction;
            }

            if (new FileInfo(stl).Length < TailleMinimale) return CodeInutile;
            var sommets = LectureStl.Lire(stl);
            if (sommets == null) return CodeInutile;

            var maillage = Indexer(ref sommets);
            Recentrer(maillage);
            EncoderPuisRenommer(maillage, destination);

            var trianglesAllege = 0;
            var methode = "aucune";
            try
            {
                var allege = Alleger(maillage, out methode);
                if (allege != null)
                {
                    EncoderPuisRenommer(allege, destination + SuffixeAllege);
                    trianglesAllege = allege.Indices.Length / 3;
                }
            }
            catch (Exception ex)
            {
                File.Delete(destination + SuffixeAllege + SuffixePartiel);
                methode = "echec";
                Console.Error.WriteLine($"Allégement : {ex.GetType().Name} : {ex.Message}");
            }

            using var processus = Process.GetCurrentProcess();
            Console.WriteLine(
                $"triangles={maillage.Indices.Length / 3} sommets={maillage.NombreSommets} "
                + $"octets={new FileInfo(destination).Length} duree={chronometre.Elapsed.TotalSeconds:F1}s "
                + $"pic={processus.PeakWorkingSet64 / (1024 * 1024)}Mo "
                + $"trianglesAllege={trianglesAllege} methode={methode}");
            return CodeReussi;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"{ex.GetType().Name} : {ex.Message}");
            return CodeEchec;
        }
        finally
        {
            if (entree != null) File.Delete(extraction);
        }
    }

    /// <summary>Extrait une entrée d'archive ZIP, RAR ou 7z vers un fichier au nom imposé.</summary>
    /// <returns><c>false</c> si la taille de l'entrée ne justifie ou ne permet pas la préparation.</returns>
    private static bool Extraire(string cheminArchive, string entree, string destination)
    {
        if (Path.GetExtension(cheminArchive).Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(cheminArchive);
            var entreeZip = zip.GetEntry(entree)
                ?? throw new FileNotFoundException("Fichier introuvable dans l'archive ZIP.");
            if (!EstExtractible(entreeZip.Length)) return false;
            using var contenuZip = entreeZip.Open();
            Copier(contenuZip, destination);
            return true;
        }

        using var archive = ArchiveFactory.OpenArchive(cheminArchive);
        var trouvee = archive.Entries.FirstOrDefault(e =>
                !e.IsDirectory && string.Equals(e.Key, entree, StringComparison.OrdinalIgnoreCase))
            ?? throw new FileNotFoundException("Fichier introuvable dans l'archive.");
        if (!EstExtractible(trouvee.Size)) return false;
        using var contenu = trouvee.OpenEntryStream();
        Copier(contenu, destination);
        return true;
    }

    /// <summary>Indique si une entrée de cette taille doit être extraite.</summary>
    private static bool EstExtractible(long taille) =>
        taille >= TailleMinimale && taille <= TailleEntreeMaximale;

    /// <summary>Écrit un flux dans un fichier.</summary>
    private static void Copier(Stream contenu, string destination)
    {
        using var sortie = File.Create(destination);
        contenu.CopyTo(sortie, 1024 * 1024);
    }

    /// <summary>Fusionne les sommets identiques et optimise l'ordre des triangles et des sommets.</summary>
    /// <param name="sommets">Sommets lus, libérés dès qu'ils ont été recopiés.</param>
    private static MaillageIndexe Indexer(ref float[]? sommets)
    {
        var nombre = sommets!.Length / 3;
        var correspondance = new uint[nombre];
        var uniques = (int)Meshopt.meshopt_generateVertexRemap(
            correspondance, null, (nuint)nombre, sommets, (nuint)nombre, 12);

        var indices = new uint[nombre];
        Meshopt.meshopt_remapIndexBuffer(indices, null, (nuint)nombre, correspondance);
        var positions = new float[uniques * 3];
        Meshopt.meshopt_remapVertexBuffer(positions, sommets, (nuint)nombre, 12, correspondance);
        sommets = null;

        Meshopt.meshopt_optimizeVertexCache(indices, indices, (nuint)nombre, (nuint)uniques);
        var utilises = (int)Meshopt.meshopt_optimizeVertexFetch(
            positions, indices, (nuint)nombre, positions, (nuint)uniques, 12);

        return new MaillageIndexe(positions, indices, utilises);
    }

    /// <summary>Produit une version décimée d'un gros maillage, sans modifier l'original.</summary>
    /// <param name="maillage">Maillage complet, recentré.</param>
    /// <param name="methode">Méthode retenue, ou « aucune ».</param>
    /// <returns>Le maillage allégé, ou <c>null</c> si le maillage est trop petit ou irréductible.</returns>
    private static MaillageIndexe? Alleger(MaillageIndexe maillage, out string methode)
    {
        methode = "aucune";
        if (maillage.Indices.Length / 3 <= SeuilDecimationTriangles) return null;

        var destination = new uint[maillage.Indices.Length];
        var nombreSource = (nuint)maillage.Indices.Length;
        var nombreSommets = (nuint)maillage.NombreSommets;
        var cible = (nuint)(TrianglesCibleAllege * 3);

        var nombre = (int)Meshopt.meshopt_simplify(
            destination, maillage.Indices, nombreSource, maillage.Positions, nombreSommets, 12,
            cible, 0.01f, 0, out _);
        var retenue = "simplify";

        if (nombre / 3 > TrianglesMaximumAllege)
        {
            nombre = (int)Meshopt.meshopt_simplify(
                destination, maillage.Indices, nombreSource, maillage.Positions, nombreSommets, 12,
                cible, 0.05f, OptionElagage, out _);
            retenue = "prune";
        }

        if (!EstAllegeAcceptable(nombre))
        {
            nombre = (int)Meshopt.meshopt_simplifySloppy(
                destination, maillage.Indices, nombreSource, maillage.Positions, nombreSommets, 12,
                null, cible, 1f, out _);
            retenue = "sloppy";
            if (!EstAllegeAcceptable(nombre)) return null;
        }

        var indices = destination.AsSpan(0, nombre).ToArray();
        Meshopt.meshopt_optimizeVertexCache(indices, indices, (nuint)nombre, nombreSommets);
        var positions = new float[maillage.NombreSommets * 3];
        var utilises = (int)Meshopt.meshopt_optimizeVertexFetch(
            positions, indices, (nuint)nombre, maillage.Positions, nombreSommets, 12);

        methode = retenue;
        return new MaillageIndexe(positions, indices, utilises);
    }

    /// <summary>Indique si un nombre d'index donne une version allégée utilisable.</summary>
    private static bool EstAllegeAcceptable(int nombreIndex) =>
        nombreIndex / 3 >= TrianglesMinimumAllege && nombreIndex / 3 <= TrianglesMaximumAllege;

    /// <summary>Place le milieu de la boîte englobante à l'origine.</summary>
    private static void Recentrer(MaillageIndexe maillage)
    {
        var (min, max) = Bornes(maillage.Positions, maillage.NombreSommets);
        for (var i = 0; i < maillage.NombreSommets * 3; i++)
        {
            var axe = i % 3;
            maillage.Positions[i] -= (float)(((double)min[axe] + max[axe]) / 2);
        }
    }

    /// <summary>Calcule la boîte englobante des sommets.</summary>
    private static (float[] Min, float[] Max) Bornes(float[] positions, int nombreSommets)
    {
        float[] min = [float.MaxValue, float.MaxValue, float.MaxValue];
        float[] max = [float.MinValue, float.MinValue, float.MinValue];
        for (var i = 0; i < nombreSommets * 3; i++)
        {
            var axe = i % 3;
            min[axe] = Math.Min(min[axe], positions[i]);
            max[axe] = Math.Max(max[axe], positions[i]);
        }
        return (min, max);
    }

    /// <summary>Calcule la boîte englobante des valeurs telles que le décodeur les restituera.</summary>
    private static (float[] Min, float[] Max) BornesFiltrees(int[] filtres)
    {
        float[] min = [float.MaxValue, float.MaxValue, float.MaxValue];
        float[] max = [float.MinValue, float.MinValue, float.MinValue];
        for (var i = 0; i < filtres.Length; i++)
        {
            var axe = i % 3;
            var valeur = (float)Math.ScaleB((filtres[i] << 8) >> 8, filtres[i] >> 24);
            min[axe] = Math.Min(min[axe], valeur);
            max[axe] = Math.Max(max[axe], valeur);
        }
        return (min, max);
    }

    /// <summary>
    /// Écrit le GLB sous un nom partiel puis le renomme, pour qu'un arrêt brutal
    /// ne laisse jamais de fichier incomplet sous le nom attendu.
    /// </summary>
    private static void EncoderPuisRenommer(MaillageIndexe maillage, string destination)
    {
        var partiel = destination + SuffixePartiel;
        Encoder(maillage, partiel);
        File.Move(partiel, destination, overwrite: true);
    }

    /// <summary>Filtre, compresse et écrit le maillage en GLB.</summary>
    private static void Encoder(MaillageIndexe maillage, string destination)
    {
        var nombreSommets = maillage.NombreSommets;
        var nombreIndex = maillage.Indices.Length;

        var filtres = new int[nombreSommets * 3];
        Meshopt.meshopt_encodeFilterExp(filtres, (nuint)nombreSommets, 12, 18, maillage.Positions, 2);

        var sommets = new byte[(int)Meshopt.meshopt_encodeVertexBufferBound((nuint)nombreSommets, 12)];
        var longueurSommets = (int)Meshopt.meshopt_encodeVertexBufferLevel(
            sommets, (nuint)sommets.Length, filtres, (nuint)nombreSommets, 12, level: 2, version: 0);
        if (longueurSommets == 0) throw new InvalidOperationException("Compression des sommets en échec.");

        Meshopt.meshopt_encodeIndexVersion(1);
        var index = new byte[(int)Meshopt.meshopt_encodeIndexBufferBound((nuint)nombreIndex, (nuint)nombreSommets)];
        var longueurIndex = (int)Meshopt.meshopt_encodeIndexBuffer(
            index, (nuint)index.Length, maillage.Indices, (nuint)nombreIndex);
        if (longueurIndex == 0) throw new InvalidOperationException("Compression des index en échec.");

        var (min, max) = BornesFiltrees(filtres);

        EcritureGlb.Ecrire(
            destination,
            sommets.AsSpan(0, longueurSommets),
            index.AsSpan(0, longueurIndex),
            nombreSommets,
            nombreIndex,
            min,
            max);
    }
}
