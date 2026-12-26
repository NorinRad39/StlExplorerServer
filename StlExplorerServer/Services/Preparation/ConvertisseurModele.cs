using System.Diagnostics;
using System.IO.Compression;
using SharpCompress.Archives;

namespace StlExplorerServer.Services.Preparation;

/// <summary>Conversion d'un STL, d'un OBJ ou d'un 3MF en GLB compressé, exécutée dans un processus séparé.</summary>
internal static class ConvertisseurModele
{
    /// <summary>Code de sortie d'une conversion réussie.</summary>
    public const int CodeReussi = 0;

    /// <summary>Code de sortie d'une conversion en échec.</summary>
    public const int CodeEchec = 2;

    /// <summary>Code de sortie d'une source trop petite, trop grosse ou non gérée.</summary>
    public const int CodeInutile = 3;

    /// <summary>Taille maximale d'une entrée d'archive à extraire.</summary>
    private const long TailleEntreeMaximale = 2L * 1024 * 1024 * 1024;

    /// <summary>Suffixe ajouté à la destination pour nommer la version allégée.</summary>
    public const string SuffixeAllege = ".allege";

    /// <summary>Suffixe d'un GLB en cours d'écriture, renommé une fois complet.</summary>
    public const string SuffixePartiel = ".partiel";

    /// <summary>Taille en dessous de laquelle la préparation n'apporte rien, selon le format.</summary>
    /// <param name="nom">Nom ou chemin du modèle.</param>
    /// <returns>La taille en octets, ou <c>null</c> si le format n'est pas géré.</returns>
    public static long? TailleMinimale(string nom) => Path.GetExtension(nom).ToLowerInvariant() switch
    {
        ".stl" or ".obj" => 5 * 1024 * 1024,
        ".3mf" => 1024 * 1024,
        _ => null
    };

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
            var nom = entree ?? source;
            if (TailleMinimale(nom) is not { } minimum)
            {
                Console.Error.WriteLine($"Format non géré : {Path.GetExtension(nom)}");
                return CodeInutile;
            }

            var fichier = source;
            if (entree != null)
            {
                if (!Extraire(source, entree, extraction, minimum)) return CodeInutile;
                fichier = extraction;
            }

            if (new FileInfo(fichier).Length < minimum) return CodeInutile;
            var scene = Lire(fichier, Path.GetExtension(nom).ToLowerInvariant());
            if (scene == null) return CodeInutile;

            EncoderPuisRenommer(scene, destination);

            long trianglesAllege = 0;
            var methode = "aucune";
            try
            {
                var allege = Allegement.Alleger(scene, out methode);
                if (allege != null)
                {
                    EncoderPuisRenommer(allege, destination + SuffixeAllege);
                    trianglesAllege = allege.TrianglesAffiches;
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
                $"triangles={scene.TrianglesAffiches} "
                + $"sommets={scene.Maillages.Sum(m => m.Primitives.Sum(p => (long)p.NombreSommets))} "
                + $"octets={new FileInfo(destination).Length} duree={chronometre.Elapsed.TotalSeconds:F1}s "
                + $"pic={processus.PeakWorkingSet64 / (1024 * 1024)}Mo "
                + $"trianglesAllege={trianglesAllege} methode={methode}");
            return CodeReussi;
        }
        catch (FormatNonGereException ex)
        {
            Console.Error.WriteLine($"Format non géré : {ex.Message}");
            return CodeInutile;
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

    /// <summary>Lit le modèle avec le lecteur de son format.</summary>
    /// <returns>La scène, ou <c>null</c> si le STL dépasse le plafond de triangles.</returns>
    private static SceneModele? Lire(string chemin, string extension) => extension switch
    {
        ".obj" => LectureObj.Lire(chemin),
        ".3mf" => Lecture3mf.Lire(chemin),
        _ => LireStl(chemin)
    };

    /// <summary>Lit un STL en une scène d'une seule primitive centrée.</summary>
    private static SceneModele? LireStl(string chemin)
    {
        var coins = LectureStl.Lire(chemin);
        if (coins == null) return null;
        var (positions, indices) = Geometrie.Fusionner(ref coins, 3);
        Geometrie.Deplacer(positions, Geometrie.Centre([positions]));
        return SceneModele.Unique(new Primitive(positions, null, null, indices, null));
    }

    /// <summary>Extrait une entrée d'archive ZIP, RAR ou 7z vers un fichier au nom imposé.</summary>
    /// <returns><c>false</c> si la taille de l'entrée ne justifie ou ne permet pas la préparation.</returns>
    private static bool Extraire(string cheminArchive, string entree, string destination, long minimum)
    {
        if (Path.GetExtension(cheminArchive).Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(cheminArchive);
            var entreeZip = zip.GetEntry(entree)
                ?? throw new FileNotFoundException("Fichier introuvable dans l'archive ZIP.");
            if (!EstExtractible(entreeZip.Length, minimum)) return false;
            using var contenuZip = entreeZip.Open();
            Copier(contenuZip, destination);
            return true;
        }

        using var archive = ArchiveFactory.OpenArchive(cheminArchive);
        var trouvee = archive.Entries.FirstOrDefault(e =>
                !e.IsDirectory && string.Equals(e.Key, entree, StringComparison.OrdinalIgnoreCase))
            ?? throw new FileNotFoundException("Fichier introuvable dans l'archive.");
        if (!EstExtractible(trouvee.Size, minimum)) return false;
        using var contenu = trouvee.OpenEntryStream();
        Copier(contenu, destination);
        return true;
    }

    /// <summary>Indique si une entrée de cette taille doit être extraite.</summary>
    private static bool EstExtractible(long taille, long minimum) =>
        taille >= minimum && taille <= TailleEntreeMaximale;

    /// <summary>Écrit un flux dans un fichier.</summary>
    private static void Copier(Stream contenu, string destination)
    {
        using var sortie = File.Create(destination);
        contenu.CopyTo(sortie, 1024 * 1024);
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
    private static void EncoderPuisRenommer(SceneModele scene, string destination)
    {
        var partiel = destination + SuffixePartiel;
        Encoder(scene, partiel);
        File.Move(partiel, destination, overwrite: true);
    }

    /// <summary>Filtre, compresse et écrit la scène en GLB.</summary>
    private static void Encoder(SceneModele scene, string destination)
    {
        Meshopt.meshopt_encodeIndexVersion(1);
        var maillages = scene.Maillages.Select(m => m.Primitives.Select(Compresser).ToList()).ToList();
        EcritureGlb.Ecrire(destination, scene, maillages);
    }

    /// <summary>Filtre et compresse les tampons d'une primitive.</summary>
    private static PrimitiveCompressee Compresser(Primitive primitive)
    {
        var nombreSommets = primitive.NombreSommets;
        var nombreIndex = primitive.Indices.Length;

        var filtres = new int[nombreSommets * 3];
        Meshopt.meshopt_encodeFilterExp(filtres, (nuint)nombreSommets, 12, 18, primitive.Positions, 2);
        var positions = new Flux(
            CompresserSommets(filtres, nombreSommets, 12), nombreSommets, 12, 5126, "VEC3", Filtre: "EXPONENTIAL");

        var index = new byte[(int)Meshopt.meshopt_encodeIndexBufferBound((nuint)nombreIndex, (nuint)nombreSommets)];
        var longueurIndex = (int)Meshopt.meshopt_encodeIndexBuffer(
            index, (nuint)index.Length, primitive.Indices, (nuint)nombreIndex);
        if (longueurIndex == 0) throw new InvalidOperationException("Compression des index en échec.");

        var (min, max) = BornesFiltrees(filtres);

        return new PrimitiveCompressee(
            positions,
            primitive.Couleurs == null ? null : CompresserCouleurs(primitive.Couleurs),
            primitive.Normales == null ? null : CompresserNormales(primitive.Normales),
            new Flux(index.AsSpan(0, longueurIndex).ToArray(), nombreIndex, 4, 5125, "SCALAR"),
            min,
            max,
            primitive.Materiau);
    }

    /// <summary>Compresse un tampon de sommets donné en mots de 32 bits.</summary>
    private static byte[] CompresserSommets(int[] mots, int nombreSommets, int pas)
    {
        var tampon = new byte[(int)Meshopt.meshopt_encodeVertexBufferBound((nuint)nombreSommets, (nuint)pas)];
        var longueur = (int)Meshopt.meshopt_encodeVertexBufferLevel(
            tampon, (nuint)tampon.Length, mots, (nuint)nombreSommets, (nuint)pas, level: 2, version: 0);
        if (longueur == 0) throw new InvalidOperationException("Compression des sommets en échec.");
        return tampon.AsSpan(0, longueur).ToArray();
    }

    /// <summary>Quantifie des couleurs linéaires sur 16 bits, avec deux octets de remplissage.</summary>
    private static Flux CompresserCouleurs(float[] couleurs)
    {
        var nombre = couleurs.Length / 3;
        var mots = new int[nombre * 2];
        for (var i = 0; i < nombre; i++)
        {
            mots[i * 2] = Quantifier(couleurs[i * 3]) | (Quantifier(couleurs[i * 3 + 1]) << 16);
            mots[i * 2 + 1] = Quantifier(couleurs[i * 3 + 2]);
        }
        return new Flux(CompresserSommets(mots, nombre, 8), nombre, 8, 5123, "VEC3", Normalise: true);
    }

    /// <summary>Ramène une composante de 0 à 1 sur un entier non signé de 16 bits.</summary>
    private static int Quantifier(float valeur) => (int)MathF.Round(Math.Clamp(valeur, 0f, 1f) * 65535f);

    /// <summary>Encode des normales en octaèdre sur 12 bits.</summary>
    private static Flux CompresserNormales(float[] normales)
    {
        var nombre = normales.Length / 3;
        var source = new float[nombre * 4];
        for (var i = 0; i < nombre; i++) Array.Copy(normales, i * 3, source, i * 4, 3);

        var filtres = new short[nombre * 4];
        Meshopt.meshopt_encodeFilterOct(filtres, (nuint)nombre, 8, 12, source);
        var mots = new int[nombre * 2];
        Buffer.BlockCopy(filtres, 0, mots, 0, nombre * 8);

        return new Flux(
            CompresserSommets(mots, nombre, 8), nombre, 8, 5122, "VEC3", Normalise: true, Filtre: "OCTAHEDRAL");
    }
}
