using System.Text.Json;

namespace StlExplorerServer.Services.Preparation;

/// <summary>Écriture d'un GLB dont le maillage est compressé par EXT_meshopt_compression.</summary>
internal static class EcritureGlb
{
    /// <summary>Signature « glTF » d'un fichier GLB.</summary>
    private const uint Signature = 0x46546C67;

    /// <summary>Type du bloc JSON.</summary>
    private const uint BlocJson = 0x4E4F534A;

    /// <summary>Type du bloc binaire.</summary>
    private const uint BlocBinaire = 0x004E4942;

    /// <summary>Écrit le fichier GLB à partir des tampons compressés.</summary>
    /// <param name="chemin">Fichier à produire.</param>
    /// <param name="sommets">Sommets compressés, filtre exponentiel.</param>
    /// <param name="index">Index compressés.</param>
    /// <param name="nombreSommets">Nombre de sommets avant compression.</param>
    /// <param name="nombreIndex">Nombre d'index avant compression.</param>
    /// <param name="min">Coin minimal de la boîte englobante des sommets filtrés.</param>
    /// <param name="max">Coin maximal de la boîte englobante des sommets filtrés.</param>
    public static void Ecrire(
        string chemin,
        ReadOnlySpan<byte> sommets,
        ReadOnlySpan<byte> index,
        int nombreSommets,
        int nombreIndex,
        float[] min,
        float[] max)
    {
        var debutIndex = Aligner(sommets.Length);
        var longueurBinaire = debutIndex + index.Length;
        var tailleSommets = (long)nombreSommets * 12;
        var tailleIndex = (long)nombreIndex * 4;

        var document = new
        {
            asset = new { version = "2.0" },
            extensionsUsed = new[] { "EXT_meshopt_compression" },
            extensionsRequired = new[] { "EXT_meshopt_compression" },
            scene = 0,
            scenes = new[] { new { nodes = new[] { 0 } } },
            nodes = new[] { new { mesh = 0 } },
            meshes = new[] { new { primitives = new[] { new { attributes = new { POSITION = 0 }, indices = 1, mode = 4 } } } },
            buffers = new object[]
            {
                new { byteLength = longueurBinaire },
                new { byteLength = tailleSommets + tailleIndex, extensions = new { EXT_meshopt_compression = new { fallback = true } } }
            },
            bufferViews = new object[]
            {
                new
                {
                    buffer = 1,
                    byteOffset = 0,
                    byteLength = tailleSommets,
                    byteStride = 12,
                    target = 34962,
                    extensions = new
                    {
                        EXT_meshopt_compression = new
                        {
                            buffer = 0,
                            byteOffset = 0,
                            byteLength = sommets.Length,
                            byteStride = 12,
                            count = nombreSommets,
                            mode = "ATTRIBUTES",
                            filter = "EXPONENTIAL"
                        }
                    }
                },
                new
                {
                    buffer = 1,
                    byteOffset = tailleSommets,
                    byteLength = tailleIndex,
                    target = 34963,
                    extensions = new
                    {
                        EXT_meshopt_compression = new
                        {
                            buffer = 0,
                            byteOffset = debutIndex,
                            byteLength = index.Length,
                            byteStride = 4,
                            count = nombreIndex,
                            mode = "TRIANGLES"
                        }
                    }
                }
            },
            accessors = new object[]
            {
                new { bufferView = 0, componentType = 5126, count = nombreSommets, type = "VEC3", min, max },
                new { bufferView = 1, componentType = 5125, count = nombreIndex, type = "SCALAR" }
            }
        };

        var json = JsonSerializer.SerializeToUtf8Bytes(document);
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
        ecrivain.Write(sommets);
        for (var i = sommets.Length; i < debutIndex; i++) ecrivain.Write((byte)0);
        ecrivain.Write(index);
        for (var i = longueurBinaire; i < tailleBlocBinaire; i++) ecrivain.Write((byte)0);
    }

    /// <summary>Lit le nombre de triangles d'un GLB produit par <see cref="Ecrire"/>.</summary>
    /// <param name="chemin">Fichier GLB à lire.</param>
    /// <returns>Le nombre de triangles.</returns>
    public static int LireNombreTriangles(string chemin)
    {
        using var lecteur = new BinaryReader(File.OpenRead(chemin));
        lecteur.BaseStream.Position = 12;
        var longueur = lecteur.ReadInt32();
        lecteur.ReadUInt32();
        using var document = JsonDocument.Parse(lecteur.ReadBytes(longueur));
        return document.RootElement.GetProperty("accessors")[1].GetProperty("count").GetInt32() / 3;
    }

    /// <summary>Arrondit une longueur au multiple de 4 supérieur.</summary>
    private static int Aligner(int longueur) => (longueur + 3) & ~3;
}
