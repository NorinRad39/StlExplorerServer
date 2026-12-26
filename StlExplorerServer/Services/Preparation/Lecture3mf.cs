using System.IO.Compression;
using System.Xml;

namespace StlExplorerServer.Services.Preparation;

/// <summary>Lecture en flux d'un 3MF, selon les règles de ThreeMFLoader et de <c>3mf-production.js</c>.</summary>
internal sealed class Lecture3mf
{
    /// <summary>Valeur d'un attribut <c>p1</c>, <c>p2</c> ou <c>p3</c> absent.</summary>
    private const int Absent = int.MinValue;

    /// <summary>Identifiant donné aux triangles sans ressource.</summary>
    private const string SansRessource = "default";

    /// <summary>Taille décompressée maximale d'une partie du 3MF.</summary>
    private const long TaillePartieMaximale = 2L * 1024 * 1024 * 1024;

    /// <summary>Profondeur maximale d'imbrication des composants.</summary>
    private const int ProfondeurMaximale = 16;

    /// <summary>Nombre maximal de nœuds dans la scène.</summary>
    private const int NoeudsMaximum = 10_000;

    /// <summary>Nombre maximal de primitives distinctes.</summary>
    private const int PrimitivesMaximum = 2_000;

    /// <summary>Nombre maximal de sommets, toutes parties confondues.</summary>
    private const long SommetsMaximum = Geometrie.TrianglesMaximum * 3;

    /// <summary>Réglages de lecture XML, sans DTD ni ressource externe.</summary>
    private static readonly XmlReaderSettings Reglages = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        IgnoreWhitespace = true
    };

    /// <summary>Objets, ressources et plateau d'une partie <c>.model</c>.</summary>
    private sealed class Partie
    {
        /// <summary>Matériaux de base par identifiant de groupe.</summary>
        public readonly Dictionary<string, List<Base>> Bases = [];

        /// <summary>Couleurs linéaires, trois flottants chacune, par identifiant de groupe.</summary>
        public readonly Dictionary<string, List<float>> Couleurs = [];

        /// <summary>Propriétés métalliques par identifiant.</summary>
        public readonly Dictionary<string, List<(string? Metal, string? Rugosite)>> Metaux = [];

        /// <summary>Identifiants des groupes de coordonnées de texture.</summary>
        public readonly HashSet<string> Textures = [];

        /// <summary>Objets par identifiant.</summary>
        public readonly Dictionary<string, Objet> Objets = [];

        /// <summary>Éléments posés sur le plateau.</summary>
        public readonly List<Reference> Elements = [];
    }

    /// <summary>Volume lu, cumulé sur toutes les parties du 3MF.</summary>
    private sealed class Compteur
    {
        /// <summary>Nombre de sommets lus.</summary>
        public long Sommets;

        /// <summary>Nombre de triangles lus.</summary>
        public long Triangles;
    }

    /// <summary>Matériau de base tel qu'écrit dans le fichier.</summary>
    /// <param name="Nom">Nom du matériau.</param>
    /// <param name="Couleur">Couleur d'affichage.</param>
    /// <param name="Proprietes">Identifiant des propriétés d'affichage.</param>
    private sealed record Base(string? Nom, string? Couleur, string? Proprietes);

    /// <summary>Renvoi vers un objet, avec sa transformation.</summary>
    /// <param name="Objet">Identifiant de l'objet.</param>
    /// <param name="Partie">Partie externe qui le contient, ou <c>null</c>.</param>
    /// <param name="Matrice">Matrice en colonne majeure, ou <c>null</c>.</param>
    private sealed record Reference(string Objet, string? Partie, float[]? Matrice);

    /// <summary>Objet d'une partie.</summary>
    private sealed class Objet
    {
        /// <summary>Ressource par défaut des triangles.</summary>
        public string? Pid;

        /// <summary>Index par défaut dans la ressource.</summary>
        public string? Pindex;

        /// <summary>Maillage de l'objet, ou <c>null</c>.</summary>
        public Triangulation? Maillage;

        /// <summary>Composants de l'objet, ou <c>null</c>.</summary>
        public List<Reference>? Composants;
    }

    /// <summary>Sommets et triangles d'un objet.</summary>
    private sealed class Triangulation
    {
        /// <summary>Trois flottants par sommet.</summary>
        public readonly List<float> Sommets = [];

        /// <summary>Trois index par triangle.</summary>
        public readonly List<int> Triangles = [];

        /// <summary>Ressources citées par les triangles.</summary>
        public readonly List<string> Identifiants = [];

        /// <summary>Rang de la ressource de chaque triangle, ou -1.</summary>
        public List<int>? Pid;

        /// <summary>Attribut <c>p1</c> de chaque triangle.</summary>
        public List<int>? P1;

        /// <summary>Attribut <c>p2</c> de chaque triangle.</summary>
        public List<int>? P2;

        /// <summary>Attribut <c>p3</c> de chaque triangle.</summary>
        public List<int>? P3;
    }

    /// <summary>Partie principale.</summary>
    private readonly Partie _racine;

    /// <summary>Parties externes par chemin.</summary>
    private readonly Dictionary<string, Partie> _externes;

    /// <summary>Maillages produits.</summary>
    private readonly List<Maillage> _maillages = [];

    /// <summary>Translation qui replace chaque maillage recentré.</summary>
    private readonly List<float[]> _translations = [];

    /// <summary>Maillage produit pour chaque objet déjà rencontré.</summary>
    private readonly Dictionary<(string?, string), int?> _maillagesParObjet = [];

    /// <summary>Matériaux produits.</summary>
    private readonly List<Materiau> _materiaux = [];

    /// <summary>Rang de chaque matériau produit.</summary>
    private readonly Dictionary<string, int> _rangsMateriaux = [];

    /// <summary>Nombre de nœuds produits.</summary>
    private int _noeuds;

    /// <summary>Nombre de primitives produites.</summary>
    private int _primitives;

    /// <summary>Nombre de triangles dessinés.</summary>
    private long _triangles;

    /// <summary>Prépare la construction de la scène à partir des parties lues.</summary>
    private Lecture3mf(Partie racine, Dictionary<string, Partie> externes)
    {
        _racine = racine;
        _externes = externes;
    }

    /// <summary>Lit un 3MF en une scène équivalente à celle du viewer.</summary>
    /// <exception cref="FormatNonGereException">Contenu que l'aperçu ne reproduirait pas.</exception>
    public static SceneModele Lire(string chemin)
    {
        using var zip = ZipFile.OpenRead(chemin);
        var entrees = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        foreach (var entree in zip.Entries) entrees[entree.FullName] = entree;

        var principal = TrouverModelePrincipal(entrees);
        var compteur = new Compteur();
        var racine = LirePartie(entrees[principal], null, compteur);

        var voulus = racine.Objets.Values
            .SelectMany(o => o.Composants ?? [])
            .Where(c => c.Partie != null)
            .GroupBy(c => c.Partie!, c => c.Objet)
            .ToDictionary(g => g.Key, g => g.ToHashSet());

        if (entrees.Keys.Any(nom => EstPartieModele(nom) && nom != principal && !voulus.ContainsKey(nom)))
            throw new FormatNonGereException("partie 3MF non référencée.");

        var externes = new Dictionary<string, Partie>();
        foreach (var (nom, identifiants) in voulus)
        {
            if (nom == principal || !entrees.TryGetValue(nom, out var entree))
                throw new FormatNonGereException("partie externe introuvable.");
            externes[nom] = LirePartie(entree, identifiants, compteur);
        }

        return new Lecture3mf(racine, externes).Construire();
    }

    /// <summary>Indique si le loader lit cette entrée comme une partie de modèle.</summary>
    private static bool EstPartieModele(string nom) =>
        nom.StartsWith("3D/", StringComparison.Ordinal) && nom.EndsWith(".model", StringComparison.Ordinal);

    /// <summary>Ouvre une partie après contrôle de sa taille.</summary>
    private static Stream Ouvrir(ZipArchiveEntry entree)
    {
        if (entree.Length > TaillePartieMaximale) throw new FormatNonGereException("partie 3MF trop grosse.");
        return entree.Open();
    }

    /// <summary>Trouve la partie principale, la même pour le loader et pour l'aplatissement.</summary>
    private static string TrouverModelePrincipal(Dictionary<string, ZipArchiveEntry> entrees)
    {
        if (!entrees.TryGetValue("_rels/.rels", out var relations))
            throw new FormatNonGereException("3MF sans fichier de relations.");

        string? cibleLoader = null, cibleType = null;
        using var flux = Ouvrir(relations);
        using var lecteur = XmlReader.Create(flux, Reglages);
        while (lecteur.Read())
        {
            if (lecteur.NodeType != XmlNodeType.Element || lecteur.LocalName != "Relationship") continue;
            var cible = lecteur.GetAttribute("Target");
            if (cible == null) continue;
            if (cible.Split('.')[^1].Equals("model", StringComparison.OrdinalIgnoreCase)) cibleLoader ??= cible;
            if (lecteur.GetAttribute("Type")?.EndsWith("3dmodel", StringComparison.OrdinalIgnoreCase) == true)
                cibleType ??= cible;
        }

        var principal = cibleType == null ? "3D/3dmodel.model" : SansBarre(cibleType);
        if (cibleLoader != "/" + principal || !EstPartieModele(principal) || !entrees.ContainsKey(principal))
            throw new FormatNonGereException("modèle principal ambigu ou introuvable.");
        return principal;
    }

    /// <summary>Retire la barre oblique initiale d'un chemin.</summary>
    private static string SansBarre(string chemin) => chemin.StartsWith('/') ? chemin[1..] : chemin;

    /// <summary>Appelle une action pour chaque élément descendant de l'élément courant.</summary>
    private static void Parcourir(XmlReader lecteur, Action<string> element)
    {
        if (lecteur.IsEmptyElement) return;
        var profondeur = lecteur.Depth;
        while (lecteur.Read() && lecteur.Depth > profondeur)
        {
            if (lecteur.NodeType == XmlNodeType.Element) element(lecteur.LocalName);
        }
    }

    /// <summary>Valeur d'un attribut, ou <c>null</c> s'il est absent ou vide.</summary>
    private static string? Attribut(XmlReader lecteur, string nom) =>
        lecteur.GetAttribute(nom) is { Length: > 0 } valeur ? valeur : null;

    /// <summary>Lit une partie de modèle.</summary>
    /// <param name="entree">Entrée de l'archive.</param>
    /// <param name="voulus">
    /// Pour une partie externe, les seuls objets à garder, sans leurs couleurs ; <c>null</c> pour la partie principale.
    /// </param>
    /// <param name="compteur">Volume déjà lu dans les autres parties, complété.</param>
    private static Partie LirePartie(ZipArchiveEntry entree, HashSet<string>? voulus, Compteur compteur)
    {
        using var flux = Ouvrir(entree);
        using var lecteur = XmlReader.Create(flux, Reglages);
        if (lecteur.MoveToContent() != XmlNodeType.Element || lecteur.LocalName != "model")
            throw new FormatNonGereException("partie 3MF sans élément model.");

        var partie = new Partie();
        var ressources = false;
        var plateau = false;
        Parcourir(lecteur, nom =>
        {
            if (nom == "resources" && !ressources)
            {
                ressources = true;
                Parcourir(lecteur, ressource => LireRessource(lecteur, ressource, partie, voulus, compteur));
            }
            else if (nom == "build" && !plateau)
            {
                plateau = true;
                Parcourir(lecteur, element =>
                {
                    if (element != "item") return;
                    var reference = LireReference(lecteur);
                    if (reference.Partie != null) throw new FormatNonGereException("p:path sur un item.");
                    partie.Elements.Add(reference);
                });
            }
        });
        while (lecteur.Read()) { }
        return partie;
    }

    /// <summary>Lit un élément placé sous <c>resources</c>.</summary>
    private static void LireRessource(
        XmlReader lecteur, string nom, Partie partie, HashSet<string>? voulus, Compteur compteur)
    {
        if (nom == "object")
        {
            LireObjet(lecteur, partie, voulus, compteur);
            return;
        }
        if (voulus != null) return;
        if (nom == "implicitfunction") throw new FormatNonGereException("fonction implicite.");

        var id = lecteur.GetAttribute("id") ?? string.Empty;
        switch (nom)
        {
            case "basematerials":
                var bases = partie.Bases[id] = [];
                Parcourir(lecteur, enfant =>
                {
                    if (enfant != "base") return;
                    bases.Add(new Base(
                        lecteur.GetAttribute("name"),
                        lecteur.GetAttribute("displaycolor"),
                        lecteur.GetAttribute("displaypropertiesid")));
                });
                break;
            case "colorgroup":
                var couleurs = partie.Couleurs[id] = [];
                Parcourir(lecteur, enfant =>
                {
                    if (enfant == "color") couleurs.AddRange(Lineariser(lecteur.GetAttribute("color")));
                });
                break;
            case "pbmetallicdisplayproperties":
                var metaux = partie.Metaux[id] = [];
                Parcourir(lecteur, enfant =>
                {
                    if (enfant != "pbmetallic") return;
                    metaux.Add((lecteur.GetAttribute("metallicness"), lecteur.GetAttribute("roughness")));
                });
                break;
            case "texture2dgroup":
                partie.Textures.Add(id);
                break;
        }
    }

    /// <summary>Convertit une couleur sRGB <c>#RRGGBB[AA]</c> en trois composantes linéaires.</summary>
    private static float[] Lineariser(string? couleur)
    {
        if (couleur == null || couleur.Length < 7 || couleur[0] != '#'
            || !couleur.Substring(1, 6).All(char.IsAsciiHexDigit))
            throw new FormatNonGereException("couleur non reconnue.");

        var composantes = new float[3];
        for (var i = 0; i < 3; i++)
        {
            var c = Convert.ToByte(couleur.Substring(1 + i * 2, 2), 16) / 255.0;
            composantes[i] = (float)(c < 0.04045
                ? c * 0.0773993808
                : Math.Pow(c * 0.9478672986 + 0.0521327014, 2.4));
        }
        return composantes;
    }

    /// <summary>Lit un objet et le range dans sa partie.</summary>
    private static void LireObjet(XmlReader lecteur, Partie partie, HashSet<string>? voulus, Compteur compteur)
    {
        var id = lecteur.GetAttribute("id");
        var externe = voulus != null;
        if (id == null || (externe && (!voulus!.Contains(id) || partie.Objets.ContainsKey(id)))) return;

        var objet = new Objet
        {
            Pid = externe ? null : Attribut(lecteur, "pid"),
            Pindex = externe ? null : Attribut(lecteur, "pindex")
        };
        Parcourir(lecteur, nom =>
        {
            if (nom == "mesh" && objet.Maillage == null)
            {
                objet.Maillage = LireTriangulation(lecteur, compteur, !externe);
            }
            else if (nom == "components" && objet.Composants == null)
            {
                if (externe) throw new FormatNonGereException("composants dans une partie externe.");
                var composants = objet.Composants = [];
                Parcourir(lecteur, enfant =>
                {
                    if (enfant == "component") composants.Add(LireReference(lecteur));
                });
            }
        });
        partie.Objets[id] = objet;
    }

    /// <summary>Lit les attributs d'un <c>component</c> ou d'un <c>item</c>.</summary>
    private static Reference LireReference(XmlReader lecteur)
    {
        var objet = lecteur.GetAttribute("objectid")
            ?? throw new FormatNonGereException("référence sans objectid.");
        var transformation = LireTransformation(lecteur.GetAttribute("transform"));
        string? chemin = null;
        if (lecteur.MoveToFirstAttribute())
        {
            do
            {
                if (lecteur.LocalName != "path" || lecteur.Prefix.Length == 0) continue;
                if (lecteur.Prefix != "p") throw new FormatNonGereException("préfixe de production inattendu.");
                chemin = SansBarre(lecteur.Value);
            }
            while (lecteur.MoveToNextAttribute());
            lecteur.MoveToElement();
        }
        return new Reference(objet, chemin, transformation);
    }

    /// <summary>Convertit les douze valeurs d'une transformation 3MF en matrice colonne majeure.</summary>
    private static float[]? LireTransformation(string? texte)
    {
        if (string.IsNullOrEmpty(texte)) return null;
        var morceaux = texte.Split(' ');
        if (morceaux.Length < 12) throw new FormatNonGereException("transformation incomplète.");
        var t = morceaux.Take(12).Select(Geometrie.Nombre).ToArray();
        return
        [
            t[0], t[1], t[2], 0,
            t[3], t[4], t[5], 0,
            t[6], t[7], t[8], 0,
            t[9], t[10], t[11], 1
        ];
    }

    /// <summary>Lit les sommets et les triangles d'un <c>mesh</c>.</summary>
    private static Triangulation LireTriangulation(XmlReader lecteur, Compteur compteur, bool avecProprietes)
    {
        var maillage = new Triangulation();
        Parcourir(lecteur, nom =>
        {
            if (nom == "vertices")
            {
                Parcourir(lecteur, enfant =>
                {
                    if (enfant != "vertex") return;
                    if (++compteur.Sommets > SommetsMaximum)
                        throw new FormatNonGereException("trop de sommets.");
                    maillage.Sommets.Add(Geometrie.Nombre(lecteur.GetAttribute("x")));
                    maillage.Sommets.Add(Geometrie.Nombre(lecteur.GetAttribute("y")));
                    maillage.Sommets.Add(Geometrie.Nombre(lecteur.GetAttribute("z")));
                });
            }
            else if (nom == "triangles")
            {
                Parcourir(lecteur, enfant =>
                {
                    if (enfant != "triangle") return;
                    if (++compteur.Triangles > Geometrie.TrianglesMaximum)
                        throw new FormatNonGereException("trop de triangles.");
                    LireTriangle(lecteur, maillage, avecProprietes);
                });
            }
        });
        return maillage;
    }

    /// <summary>Lit un <c>triangle</c> et, dans la partie principale, ses propriétés.</summary>
    private static void LireTriangle(XmlReader lecteur, Triangulation maillage, bool avecProprietes)
    {
        var rang = maillage.Triangles.Count / 3;
        maillage.Triangles.Add(Geometrie.Entier(lecteur.GetAttribute("v1")));
        maillage.Triangles.Add(Geometrie.Entier(lecteur.GetAttribute("v2")));
        maillage.Triangles.Add(Geometrie.Entier(lecteur.GetAttribute("v3")));
        if (!avecProprietes) return;

        var ressource = -1;
        if (Attribut(lecteur, "pid") is { } pid)
        {
            ressource = maillage.Identifiants.IndexOf(pid);
            if (ressource < 0)
            {
                if (maillage.Identifiants.Count >= PrimitivesMaximum)
                    throw new FormatNonGereException("trop d'identifiants de couleur.");
                ressource = maillage.Identifiants.Count;
                maillage.Identifiants.Add(pid);
            }
        }
        Completer(ref maillage.Pid, ressource, -1, rang);
        Completer(ref maillage.P1, Propriete(lecteur, "p1"), Absent, rang);
        Completer(ref maillage.P2, Propriete(lecteur, "p2"), Absent, rang);
        Completer(ref maillage.P3, Propriete(lecteur, "p3"), Absent, rang);
    }

    /// <summary>Index d'un attribut de propriété, ou <see cref="Absent"/>.</summary>
    private static int Propriete(XmlReader lecteur, string nom) =>
        Attribut(lecteur, nom) is { } valeur ? Geometrie.Entier(valeur) : Absent;

    /// <summary>Ajoute une valeur à une liste créée seulement à la première valeur présente.</summary>
    private static void Completer(ref List<int>? liste, int valeur, int absent, int rang)
    {
        if (liste == null)
        {
            if (valeur == absent) return;
            liste = new List<int>(Enumerable.Repeat(absent, rang));
        }
        liste.Add(valeur);
    }

    /// <summary>Construit la scène à partir des éléments du plateau.</summary>
    private SceneModele Construire()
    {
        var chemin = new HashSet<(string?, string)>();
        var racines = _racine.Elements.Select(e => Instancier(e, chemin)).ToList();
        if (_triangles == 0) throw new FormatNonGereException("3MF sans triangle.");
        return new SceneModele(_maillages, _materiaux, racines, _triangles);
    }

    /// <summary>Produit le nœud d'une instance d'objet et de ses composants.</summary>
    private Noeud Instancier(Reference reference, HashSet<(string?, string)> chemin)
    {
        var cle = (reference.Partie, reference.Objet);
        var partie = reference.Partie == null ? _racine : _externes[reference.Partie];
        if (!partie.Objets.TryGetValue(reference.Objet, out var objet))
            throw new FormatNonGereException("objet introuvable.");
        if (++_noeuds > NoeudsMaximum) throw new FormatNonGereException("trop de nœuds.");
        if (chemin.Count >= ProfondeurMaximale || !chemin.Add(cle))
            throw new FormatNonGereException("composants cycliques ou trop profonds.");

        var enfants = new List<Noeud>();
        if (objet.Maillage != null)
        {
            if (!_maillagesParObjet.TryGetValue(cle, out var rang))
                _maillagesParObjet[cle] = rang = ConstruireMaillage(objet, objet.Maillage);
            if (rang is { } maillage)
            {
                _triangles += _maillages[maillage].Primitives.Sum(p => (long)p.NombreTriangles);
                if (_triangles > Geometrie.TrianglesMaximum) throw new FormatNonGereException("trop de triangles.");
                if (++_noeuds > NoeudsMaximum) throw new FormatNonGereException("trop de nœuds.");
                enfants.Add(new Noeud(_translations[maillage], maillage, []));
            }
        }
        else if (objet.Composants != null)
        {
            foreach (var composant in objet.Composants) enfants.Add(Instancier(composant, chemin));
        }
        else
        {
            throw new FormatNonGereException("objet sans maillage ni composant.");
        }

        chemin.Remove(cle);
        return new Noeud(reference.Matrice, null, enfants);
    }

    /// <summary>Découpe un objet en primitives selon ses ressources, puis le recentre.</summary>
    /// <returns>Le rang du maillage, ou <c>null</c> si l'objet n'a aucun triangle.</returns>
    private int? ConstruireMaillage(Objet objet, Triangulation maillage)
    {
        var nombre = maillage.Triangles.Count / 3;
        if (nombre == 0) return null;

        var groupes = new Dictionary<string, List<int>>();
        for (var t = 0; t < nombre; t++)
        {
            var rang = maillage.Pid?[t] ?? -1;
            var pid = rang >= 0 ? maillage.Identifiants[rang] : objet.Pid ?? SansRessource;
            if (!groupes.TryGetValue(pid, out var groupe)) groupes[pid] = groupe = [];
            groupe.Add(t);
        }
        if (groupes.Count > 1 && groupes.ContainsKey(SansRessource))
            throw new FormatNonGereException("triangles colorés et par défaut dans le même objet.");

        var correspondance = new int[maillage.Sommets.Count / 3];
        Array.Fill(correspondance, -1);
        var primitives = new List<Primitive>();
        foreach (var (pid, selection) in groupes)
        {
            if (_racine.Textures.Contains(pid)) throw new FormatNonGereException("texture.");
            if (_racine.Bases.TryGetValue(pid, out var bases))
            {
                foreach (var (index, triangles) in RepartirParBase(objet, maillage, selection))
                {
                    var materiau = RangMateriau($"base|{pid}|{index}", () => CreerMateriauDeBase(bases, index));
                    primitives.Add(Isoler(maillage, triangles, materiau, correspondance));
                }
            }
            else if (_racine.Couleurs.TryGetValue(pid, out var couleurs))
            {
                var materiau = RangMateriau("couleurs", () => new Materiau(null, [1, 1, 1, 1], 0.45f, 0));
                primitives.Add(Colorer(objet, maillage, selection, couleurs, materiau));
            }
            else if (pid == SansRessource)
            {
                var materiau = RangMateriau(SansRessource, () => new Materiau("__DEFAULT", [1, 1, 1, 1], 0.45f, 0));
                primitives.Add(Isoler(maillage, selection, materiau, correspondance));
            }
            else
            {
                throw new FormatNonGereException("ressource de triangle non gérée.");
            }
        }

        _primitives += primitives.Count;
        if (_primitives > PrimitivesMaximum) throw new FormatNonGereException("trop de primitives.");

        var centre = Geometrie.Centre(primitives.Select(p => p.Positions));
        foreach (var primitive in primitives) Geometrie.Deplacer(primitive.Positions, centre);
        _translations.Add([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, centre[0], centre[1], centre[2], 1]);
        _maillages.Add(new Maillage(primitives));
        return _maillages.Count - 1;
    }

    /// <summary>Répartit des triangles par index de matériau de base.</summary>
    private static SortedDictionary<int, List<int>> RepartirParBase(
        Objet objet, Triangulation maillage, List<int> selection)
    {
        var defaut = objet.Pindex == null ? Absent : Geometrie.Entier(objet.Pindex);
        var groupes = new SortedDictionary<int, List<int>>();
        foreach (var t in selection)
        {
            var index = maillage.P1?[t] ?? Absent;
            if (index == Absent) index = defaut;
            if (!groupes.TryGetValue(index, out var groupe)) groupes[index] = groupe = [];
            groupe.Add(t);
        }
        return groupes;
    }

    /// <summary>Rang d'un matériau, créé à sa première utilisation.</summary>
    private int RangMateriau(string cle, Func<Materiau> creer)
    {
        if (_rangsMateriaux.TryGetValue(cle, out var rang)) return rang;
        _materiaux.Add(creer());
        return _rangsMateriaux[cle] = _materiaux.Count - 1;
    }

    /// <summary>Traduit un matériau de base comme le fait le loader.</summary>
    private Materiau CreerMateriauDeBase(List<Base> bases, int index)
    {
        if (index < 0 || index >= bases.Count) throw new FormatNonGereException("matériau de base introuvable.");
        var source = bases[index];
        var couleur = Lineariser(source.Couleur);
        var opacite = 1f;
        if (source.Couleur!.Length == 9)
        {
            if (!source.Couleur.Substring(7, 2).All(char.IsAsciiHexDigit))
                throw new FormatNonGereException("opacité non reconnue.");
            opacite = Convert.ToByte(source.Couleur.Substring(7, 2), 16) / 255f;
        }

        var rugosite = 0.45f;
        var metal = 0f;
        if (source.Proprietes != null && _racine.Metaux.TryGetValue(source.Proprietes, out var metaux))
        {
            if (index >= metaux.Count) throw new FormatNonGereException("propriété métallique introuvable.");
            metal = Geometrie.Nombre(metaux[index].Metal);
            rugosite = Geometrie.Nombre(metaux[index].Rugosite);
        }
        return new Materiau(source.Nom, [couleur[0], couleur[1], couleur[2], opacite], rugosite, metal);
    }

    /// <summary>Produit une primitive sans couleurs en ne gardant que les sommets de la sélection.</summary>
    /// <param name="maillage">Maillage de l'objet.</param>
    /// <param name="selection">Rangs des triangles à garder.</param>
    /// <param name="materiau">Rang du matériau.</param>
    /// <param name="correspondance">Tableau de travail rempli de -1, rendu dans le même état.</param>
    private static Primitive Isoler(Triangulation maillage, List<int> selection, int materiau, int[] correspondance)
    {
        var indices = new uint[selection.Count * 3];
        var utilises = new List<int>();
        var position = 0;
        foreach (var t in selection)
        {
            for (var k = 0; k < 3; k++)
            {
                var sommet = maillage.Triangles[t * 3 + k];
                if (sommet < 0 || sommet >= correspondance.Length)
                    throw new FormatNonGereException("index hors bornes.");
                if (correspondance[sommet] < 0)
                {
                    correspondance[sommet] = utilises.Count;
                    utilises.Add(sommet);
                }
                indices[position++] = (uint)correspondance[sommet];
            }
        }

        var positions = new float[utilises.Count * 3];
        for (var i = 0; i < utilises.Count; i++)
        {
            for (var k = 0; k < 3; k++) positions[i * 3 + k] = maillage.Sommets[utilises[i] * 3 + k];
            correspondance[utilises[i]] = -1;
        }
        return new Primitive(Geometrie.Optimiser(positions, 3, indices), null, null, indices, materiau);
    }

    /// <summary>Produit une primitive colorée par sommet, en fusionnant les couples position et couleur.</summary>
    private static Primitive Colorer(
        Objet objet, Triangulation maillage, List<int> selection, List<float> couleurs, int materiau)
    {
        var defaut = objet.Pindex == null ? Absent : Geometrie.Entier(objet.Pindex);
        var nombreSommets = maillage.Sommets.Count / 3;
        var nombreCouleurs = couleurs.Count / 3;
        var coins = new float[selection.Count * 18];
        var position = 0;
        Span<int> proprietes = stackalloc int[3];
        foreach (var t in selection)
        {
            proprietes[0] = maillage.P1?[t] ?? Absent;
            if (proprietes[0] == Absent) proprietes[0] = defaut;
            proprietes[1] = maillage.P2?[t] ?? Absent;
            if (proprietes[1] == Absent) proprietes[1] = proprietes[0];
            proprietes[2] = maillage.P3?[t] ?? Absent;
            if (proprietes[2] == Absent) proprietes[2] = proprietes[0];

            for (var k = 0; k < 3; k++)
            {
                var sommet = maillage.Triangles[t * 3 + k];
                var couleur = proprietes[k];
                if (sommet < 0 || sommet >= nombreSommets || couleur < 0 || couleur >= nombreCouleurs)
                    throw new FormatNonGereException("index hors bornes.");
                for (var i = 0; i < 3; i++) coins[position + i] = maillage.Sommets[sommet * 3 + i];
                for (var i = 0; i < 3; i++) coins[position + 3 + i] = couleurs[couleur * 3 + i];
                position += 6;
            }
        }

        float[]? tampon = coins;
        var (sommets, indices) = Geometrie.Fusionner(ref tampon, 6);
        return new Primitive(
            Geometrie.Extraire(sommets, 6, 0), Geometrie.Extraire(sommets, 6, 3), null, indices, materiau);
    }
}
