using System.Runtime.InteropServices;

namespace StlExplorerServer.Services.Preparation;

/// <summary>Liaisons vers la bibliothèque native meshoptimizer 1.3.</summary>
internal static class Meshopt
{
    /// <summary>Nom de la bibliothèque native, sans préfixe ni extension.</summary>
    private const string Lib = "meshoptimizer";

    /// <summary>Construit la table de correspondance qui fusionne les sommets identiques.</summary>
    [DllImport(Lib)]
    internal static extern nuint meshopt_generateVertexRemap(uint[] destination, uint[]? indices, nuint indexCount, float[] vertices, nuint vertexCount, nuint vertexSize);

    /// <summary>Applique la table de correspondance aux index.</summary>
    [DllImport(Lib)]
    internal static extern void meshopt_remapIndexBuffer(uint[] destination, uint[]? indices, nuint indexCount, uint[] remap);

    /// <summary>Applique la table de correspondance aux sommets.</summary>
    [DllImport(Lib)]
    internal static extern void meshopt_remapVertexBuffer(float[] destination, float[] vertices, nuint vertexCount, nuint vertexSize, uint[] remap);

    /// <summary>Réordonne les triangles pour le cache de sommets.</summary>
    [DllImport(Lib)]
    internal static extern void meshopt_optimizeVertexCache(uint[] destination, uint[] indices, nuint indexCount, nuint vertexCount);

    /// <summary>Réordonne les sommets dans leur ordre d'utilisation.</summary>
    [DllImport(Lib)]
    internal static extern nuint meshopt_optimizeVertexFetch(float[] destination, uint[] indices, nuint indexCount, float[] vertices, nuint vertexCount, nuint vertexSize);

    /// <summary>Encode des flottants en mantisse et exposant avant compression.</summary>
    [DllImport(Lib)]
    internal static extern void meshopt_encodeFilterExp(int[] destination, nuint count, nuint stride, int bits, float[] data, int mode);

    /// <summary>Taille maximale du tampon de sommets compressé.</summary>
    [DllImport(Lib)]
    internal static extern nuint meshopt_encodeVertexBufferBound(nuint vertexCount, nuint vertexSize);

    /// <summary>Compresse un tampon de sommets avec le niveau et la version de format demandés.</summary>
    [DllImport(Lib)]
    internal static extern nuint meshopt_encodeVertexBufferLevel(byte[] buffer, nuint bufferSize, int[] vertices, nuint vertexCount, nuint vertexSize, int level, int version);

    /// <summary>Choisit la version du format de compression des index.</summary>
    [DllImport(Lib)]
    internal static extern void meshopt_encodeIndexVersion(int version);

    /// <summary>Taille maximale du tampon d'index compressé.</summary>
    [DllImport(Lib)]
    internal static extern nuint meshopt_encodeIndexBufferBound(nuint indexCount, nuint vertexCount);

    /// <summary>Compresse un tampon d'index de triangles.</summary>
    [DllImport(Lib)]
    internal static extern nuint meshopt_encodeIndexBuffer(byte[] buffer, nuint bufferSize, uint[] indices, nuint indexCount);

    /// <summary>Réduit le nombre de triangles en respectant la topologie et une erreur maximale.</summary>
    [DllImport(Lib)]
    internal static extern nuint meshopt_simplify(uint[] destination, uint[] indices, nuint indexCount, float[] vertexPositions, nuint vertexCount, nuint stride, nuint targetIndexCount, float targetError, uint options, out float resultError);

    /// <summary>Réduit le nombre de triangles sans respecter la topologie.</summary>
    [DllImport(Lib)]
    internal static extern nuint meshopt_simplifySloppy(uint[] destination, uint[] indices, nuint indexCount, float[] vertexPositions, nuint vertexCount, nuint stride, byte[]? vertexLock, nuint targetIndexCount, float targetError, out float resultError);

    /// <summary>Réduit le nombre de triangles en tenant compte d'attributs pondérés.</summary>
    [DllImport(Lib)]
    internal static extern nuint meshopt_simplifyWithAttributes(uint[] destination, uint[] indices, nuint indexCount, float[] vertexPositions, nuint vertexCount, nuint stride, float[] vertexAttributes, nuint attributeStride, float[] attributeWeights, nuint attributeCount, byte[]? vertexLock, nuint targetIndexCount, float targetError, uint options, out float resultError);

    /// <summary>Encode des vecteurs unitaires en octaèdre avant compression.</summary>
    [DllImport(Lib)]
    internal static extern void meshopt_encodeFilterOct(short[] destination, nuint count, nuint stride, int bits, float[] data);
}
