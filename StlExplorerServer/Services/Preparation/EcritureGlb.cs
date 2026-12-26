using System.Text.Json;
using System.Text.Json.Serialization;

namespace StlExplorerServer.Services.Preparation;

/// <summary>Tampon compressé d'un attribut ou des index d'une primitive.</summary>
/// <param name="Donnees">Octets compressés.</param>
/// <param name="Nombre">Nombre d'éléments avant compression.</param>
/// <param name="Pas">Taille d'un élément avant compression.</param>
/// <param name="TypeComposant">Type glTF d'une composante.</param>
/// <param name="Type">Forme glTF d'un élément, « SCALAR » pour les index.</param>
/// <param name="Normalise">Indique si les entiers représentent des valeurs normalisées.</param>
/// <param name="Filtre">Filtre meshopt appliqué avant compression, ou <c>null</c>.</param>
internal sealed record Flux(
    byte[] Donnees, int Nombre, int Pas, int TypeComposant, string Type,
    bool Normalise = false, string? Filtre = null);

/// <summary>Primitive prête à être écrite.</summary>
/// <param name="Positions">Positions compressées.</param>
/// <param name="Couleurs">Couleurs compressées, ou <c>null</c>.</param>
/// <param name="Normales">Normales compressées, ou <c>null</c>.</param>
/// <param name="Indices">Index compressés.</param>
/// <param name="Min">Coin minimal de la boîte englobante des positions filtrées.</param>
/// <param name="Max">Coin maximal de la boîte englobante des positions filtrées.</param>
/// <param name="Materiau">Rang du matériau, ou <c>null</c>.</param>
internal sealed record PrimitiveCompressee(
    Flux Positions, Flux? Couleurs, Flux? Normales, Flux Indices, float[] Min, float[] Max, int? Materiau);

/// <summary>Écriture d'un GLB dont les maillages sont compressés par EXT_meshopt_compression.</summary>
internal static class EcritureGlb
{
    /// <summary>Signature « glTF » d'un fichier GLB.</summary>
    private const uint Signature = 0x46546C67;

    /// <summary>Type du bloc JSON.</summary>
    private const uint BlocJson = 0x4E4F534A;

    /// <summary>Type du bloc binaire.</summary>
    private const uint BlocBinaire = 0x004E4942;

    /// <summary>Options du JSON, qui omettent les propriétés absentes.</summary>
    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>Écrit le fichier GLB d'une scène.</summary>
    /// <param name="chemin">Fichier à produire.</param>
    /// <param name="scene">Arbre, matériaux et nombre de triangles.</param>
    /// <param name="maillages">Primitives compressées de chaque maillage de la scène.</param>
    public static void Ecrire(string chemin, SceneModele scene, List<List<PrimitiveCompressee>> maillages)
    {
        var vues = new List<object>();
        var acces = new List<object>();
        var blocs = new List<(int Debut, byte[] Donnees)>();
        var longueurBinaire = 0;
        long longueurRepli = 0;

        int Ajouter(Flux flux, float[]? min = null, float[]? max = null)
        {
            var debut = Aligner(longueurBinaire);
            var longueur = (long)flux.Nombre * flux.Pas;
            var index = flux.Type == "SCALAR";
            vues.Add(new
            {
                buffer = 1,
                byteOffset = longueurRepli,
                byteLength = longueur,
                byteStride = index ? (int?)null : flux.Pas,
                target = index ? 34963 : 34962,
                extensions = new
                {
                    EXT_meshopt_compression = new
                    {
                        buffer = 0,
                        byteOffset = debut,
                        byteLength = flux.Donnees.Length,
                        byteStride = flux.Pas,
                        count = flux.Nombre,
                        mode = index ? "TRIANGLES" : "ATTRIBUTES",
                        filter = flux.Filtre
                    }
                }
            });
            acces.Add(new
            {
                bufferView = vues.Count - 1,
                componentType = flux.TypeComposant,
                normalized = flux.Normalise ? true : (bool?)null,
                count = flux.Nombre,
                type = flux.Type,
                min,
                max
            });
            blocs.Add((debut, flux.Donnees));
            longueurBinaire = debut + flux.Donnees.Length;
            longueurRepli += longueur;
            return acces.Count - 1;
        }

        var meshes = maillages.Select(maillage => new
        {
            primitives = maillage.Select(p => new
            {
                attributes = new
                {
                    POSITION = Ajouter(p.Positions, p.Min, p.Max),
                    NORMAL = p.Normales == null ? (int?)null : Ajouter(p.Normales),
                    COLOR_0 = p.Couleurs == null ? (int?)null : Ajouter(p.Couleurs)
                },
                indices = Ajouter(p.Indices),
                material = p.Materiau,
                mode = 4
            }).ToList()
        }).ToList();

        var noeuds = new List<object?>();

        int AjouterNoeud(Noeud noeud)
        {
            var rang = noeuds.Count;
            noeuds.Add(null);
            var enfants = noeud.Enfants.Select(AjouterNoeud).ToArray();
            noeuds[rang] = new
            {
                matrix = noeud.Matrice,
                mesh = noeud.Maillage,
                children = enfants.Length == 0 ? null : enfants
            };
            return rang;
        }

        var racines = scene.Racines.Select(AjouterNoeud).ToArray();

        var materiaux = scene.Materiaux.Count == 0
            ? null
            : scene.Materiaux.Select(m => new
            {
                name = m.Nom,
                pbrMetallicRoughness = new
                {
                    baseColorFactor = m.CouleurLineaire4,
                    metallicFactor = m.Metal,
                    roughnessFactor = m.Rugosite
                }
            }).ToArray();

        string[] extensions = maillages.Any(m => m.Any(p => p.Normales != null))
            ? ["EXT_meshopt_compression", "KHR_mesh_quantization"]
            : ["EXT_meshopt_compression"];

        var document = new
        {
            asset = new { version = "2.0", extras = new { triangles = scene.TrianglesAffiches } },
            extensionsUsed = extensions,
            extensionsRequired = extensions,
            scene = 0,
            scenes = new[] { new { nodes = racines } },
            nodes = noeuds,
            meshes,
            materials = materiaux,
            buffers = new object[]
            {
                new { byteLength = longueurBinaire },
                new { byteLength = longueurRepli, extensions = new { EXT_meshopt_compression = new { fallback = true } } }
            },
            bufferViews = vues,
            accessors = acces
        };

        var json = JsonSerializer.SerializeToUtf8Bytes(document, Options);
        var tailleBlocJson = Aligner(json.Length);
        var tailleBlocBinaire = Aligner(longueurBinaire);

        using var ecrivain = new BinaryWriter(File.Create(chemin));
        ecrivain.Write(Signature);
        ecrivain.Write(2u);
        ecrivain.Write((uint)(12 + 8 + tailleBlocJson + 8 + tailleBlocBinaire));

        ecrivain.Write((uint)tailleBlocJson);
        ecrivain.Write(BlocJson);
        ecrivain.Write(json);
        for (var i = json.Length; i < tailleBlocJson; i++) ecrivain.Write((byte)' ');

        ecrivain.Write((uint)tailleBlocBinaire);
        ecrivain.Write(BlocBinaire);
        var ecrits = 0;
        foreach (var (debut, donnees) in blocs)
        {
            for (; ecrits < debut; ecrits++) ecrivain.Write((byte)0);
            ecrivain.Write(donnees);
            ecrits += donnees.Length;
        }
        for (; ecrits < tailleBlocBinaire; ecrits++) ecrivain.Write((byte)0);
    }

    /// <summary>Lit le nombre de triangles affichés d'un GLB produit par <see cref="Ecrire"/>.</summary>
    /// <param name="chemin">Fichier GLB à lire.</param>
    /// <returns>Le nombre de triangles.</returns>
    public static int LireNombreTriangles(string chemin)
    {
        using var lecteur = new BinaryReader(File.OpenRead(chemin));
        lecteur.BaseStream.Position = 12;
        var longueur = lecteur.ReadInt32();
        lecteur.ReadUInt32();
        using var document = JsonDocument.Parse(lecteur.ReadBytes(longueur));
        return document.RootElement.GetProperty("asset").GetProperty("extras").GetProperty("triangles").GetInt32();
    }

    /// <summary>Arrondit une longueur au multiple de 4 supérieur.</summary>
    private static int Aligner(int longueur) => (longueur + 3) & ~3;
}
