using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;

namespace PointDeviation
{
    /// <summary>
    /// Estrae i triangoli degli elementi di modello (coordinate Revit, piedi) e costruisce il BVH.
    /// Può includere i modelli collegati: la loro geometria viene portata nel sistema del modello ospite
    /// con la trasformazione totale dell'istanza di link.
    /// </summary>
    internal static class ModelMeshExtractor
    {
        /// <summary>Voce 305: collegamenti entrati nell'ultima analisi (id delle istanze).</summary>
        public static readonly List<long> LastLinkIds = new List<long>();

        public static TriangleBvh Build(Document doc, View view, ICollection<ElementId> selection,
            Outline limit, bool includeLinks,
            out int elementCount, out int triangleCount, out int linkCount)
        {
            elementCount = 0;
            triangleCount = 0;
            linkCount = 0;
            LastLinkIds.Clear();   // voce 305
            LinkCacheHits = 0; FaceOnce = 0; FaceMixed = 0;   // voce 332, 333

            var opt = new Options
            {
                DetailLevel = ViewDetailLevel.Fine,
                ComputeReferences = false,
                IncludeNonVisibleObjects = false
            };

            var verts = new List<double>(1 << 20);
            int tris = 0;
            int elems = 0;

            // ------------------------------------------------------------ modello ospite
            IEnumerable<Element> source;
            if (selection != null)
            {
                var list = new List<Element>();
                foreach (ElementId id in selection)
                {
                    Element e = doc.GetElement(id);
                    if (e != null) list.Add(e);
                }
                source = list;
            }
            else
            {
                if (view == null || view is ViewSheet || view is ViewSchedule)
                    throw new InvalidOperationException(L.T("Attiva una vista 3D, una pianta o una sezione."));

                FilteredElementCollector col = new FilteredElementCollector(doc, view.Id).WhereElementIsNotElementType();
                if (limit != null) col = col.WherePasses(new BoundingBoxIntersectsFilter(limit));
                source = col;
            }

            foreach (Element e in source)
            {
                int n = AddElement(e, opt, null, verts);
                if (n > 0) { tris += n; elems++; }
            }

            // ------------------------------------------------------------ modelli collegati
            // In modalità selezione si usano solo i link selezionati; altrimenti tutti, se richiesto.
            int hostTris = tris;   // voce 259: i triangoli dei link vengono dopo quelli del modello in uso
            if (includeLinks || selection != null)
            {
                foreach (Element el in new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)))
                {
                    var li = el as RevitLinkInstance;
                    if (li == null) continue;

                    bool wanted = selection != null ? selection.Contains(li.Id) : includeLinks;
                    if (!wanted) continue;

                    Document linkDoc = li.GetLinkDocument();
                    if (linkDoc == null) continue; // link non caricato

                    Transform xf = li.GetTotalTransform();

                    int before = tris;
                    // voce 332: i collegamenti non cambiano durante la sessione: i loro triangoli (gia' nelle coordinate del
                    // progetto, per questa zona) si tengono in memoria e la seconda analisi non li rilegge da Revit
                    string key = LinkKey(linkDoc, xf, limit);
                    LinkTris hit = null;
                    if (!AdvancedSettings.Current.NoLinkTriCache) lock (_linkCache) { if (_linkCache.TryGetValue(key, out hit) && !ReferenceEquals(hit.Doc, linkDoc)) hit = null; }
                    if (hit != null)
                    {
                        verts.AddRange(hit.Verts); tris += hit.Tris; elems += hit.Elems; LinkCacheHits++;
                    }
                    else
                    {
                        FilteredElementCollector lc = new FilteredElementCollector(linkDoc).WhereElementIsNotElementType();
                        if (limit != null) lc = lc.WherePasses(new BoundingBoxIntersectsFilter(ToLinkOutline(limit, xf)));
                        int vStart = verts.Count, eBefore = elems;
                        foreach (Element le in lc)
                        {
                            int n = AddElement(le, opt, xf, verts);
                            if (n > 0) { tris += n; elems++; }
                        }
                        if (!AdvancedSettings.Current.NoLinkTriCache && tris - before <= 3000000)
                        {
                            var arr = new double[verts.Count - vStart]; verts.CopyTo(vStart, arr, 0, arr.Length);
                            lock (_linkCache)
                            {
                                // un solo stato per collegamento (si tolgono le zone vecchie dello stesso documento)
                                var old = new List<string>(); foreach (var kv in _linkCache) if (ReferenceEquals(kv.Value.Doc, linkDoc) || kv.Value.Doc == null || !kv.Value.Doc.IsValidObject) old.Add(kv.Key);
                                foreach (string k in old) _linkCache.Remove(k);
                                _linkCache[key] = new LinkTris { Doc = linkDoc, Verts = arr, Tris = tris - before, Elems = elems - eBefore };
                            }
                        }
                    }
                    if (tris > before) { linkCount++; LastLinkIds.Add(li.Id.Value); }
                }
            }

            elementCount = elems;
            triangleCount = tris;
            if (tris == 0) return null;
            // voce 331: zona della nuvola allargata della distanza massima (limit), per scartare i triangoli lontani
            bool farCull = !AdvancedSettings.Current.NoAnalysisFarCull;
            double[] keep = farCull && limit != null ? new[] { limit.MinimumPoint.X, limit.MinimumPoint.Y, limit.MinimumPoint.Z, limit.MaximumPoint.X, limit.MaximumPoint.Y, limit.MaximumPoint.Z } : null;
            return new TriangleBvh(verts.ToArray(), tris, hostTris, keep, farCull);
        }

        // voce 332: triangoli dei collegamenti tenuti in memoria tra un'analisi e l'altra, e contatori per il registro
        private sealed class LinkTris { public Document Doc; public double[] Verts; public int Tris, Elems; }
        private static readonly Dictionary<string, LinkTris> _linkCache = new Dictionary<string, LinkTris>();
        public static int LinkCacheHits, FaceOnce, FaceMixed;
        public static void ClearLinkCache() { lock (_linkCache) _linkCache.Clear(); }
        private static string LinkKey(Document linkDoc, Transform xf, Outline limit)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append(linkDoc.PathName).Append('|').Append(linkDoc.Title).Append('|').Append(AdvancedSettings.Current.NoFaceNormalOnce ? 0 : 1);
            System.Action<XYZ> add = p => sb.Append('|').Append(p.X.ToString("R")).Append(',').Append(p.Y.ToString("R")).Append(',').Append(p.Z.ToString("R"));
            add(xf.Origin); add(xf.BasisX); add(xf.BasisY); add(xf.BasisZ);
            if (limit != null) { add(limit.MinimumPoint); add(limit.MaximumPoint); }
            return sb.ToString();
        }

        /// <summary>Bounding box del limite espresso nel sistema di coordinate del link (assi allineati al link).</summary>
        private static Outline ToLinkOutline(Outline o, Transform xf)
        {
            Transform inv = xf.Inverse;
            XYZ a = o.MinimumPoint, b = o.MaximumPoint;

            double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
            for (int i = 0; i < 8; i++)
            {
                XYZ p = inv.OfPoint(new XYZ(
                    (i & 1) == 0 ? a.X : b.X,
                    (i & 2) == 0 ? a.Y : b.Y,
                    (i & 4) == 0 ? a.Z : b.Z));
                if (p.X < minX) minX = p.X; if (p.X > maxX) maxX = p.X;
                if (p.Y < minY) minY = p.Y; if (p.Y > maxY) maxY = p.Y;
                if (p.Z < minZ) minZ = p.Z; if (p.Z > maxZ) maxZ = p.Z;
            }
            return new Outline(new XYZ(minX, minY, minZ), new XYZ(maxX, maxY, maxZ));
        }

        /// <summary>Voce 278: triangoli di un elemento (per la mesh della profondità, DepthMesh).</summary>
        internal static int AddElementPublic(Element e, Options opt, Transform xf, List<double> verts) { return AddElement(e, opt, xf, verts); }

        private static int AddElement(Element e, Options opt, Transform xf, List<double> verts)
        {
            if (e.Category == null || e.Category.CategoryType != CategoryType.Model) return 0;
            if (e is RevitLinkInstance || e is PointCloudInstance) return 0;

            GeometryElement ge = null;
            try { ge = e.get_Geometry(opt); } catch { }
            if (ge == null) return 0;

            return Collect(ge, verts, xf);
        }

        /// <summary>Normale esterna di una faccia curva nel baricentro del triangolo, null se non calcolabile.</summary>
        private static XYZ CurvedFaceNormal(Face face, XYZ a, XYZ b, XYZ c)
        {
            try
            {
                XYZ centroid = (a + b + c) / 3.0;
                IntersectionResult ir = face.Project(centroid);
                return ir != null ? face.ComputeNormal(ir.UVPoint) : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Controllo finale del verso dei triangoli di un solido: con le normali verso l'esterno il volume
        /// con segno (somma dei tetraedri dall'origine) è positivo. Se è negativo, le normali di Revit
        /// erano rivolte verso l'interno e si girano tutti i triangoli del solido. Così il segno
        /// della distanza non dipende dalla convenzione delle normali delle facce.
        /// </summary>
        private static void OrientOutward(List<double> v, int start)
        {
            int end = v.Count;
            if (end - start < 9 * 4) return; // meno di 4 triangoli: non è un solido chiuso

            // origine locale vicina al solido, per non perdere precisione con coordinate grandi
            double ox = v[start], oy = v[start + 1], oz = v[start + 2];
            double vol = 0.0;
            for (int o = start; o < end; o += 9)
            {
                double ax = v[o] - ox, ay = v[o + 1] - oy, az = v[o + 2] - oz;
                double bx = v[o + 3] - ox, by = v[o + 4] - oy, bz = v[o + 5] - oz;
                double cx = v[o + 6] - ox, cy = v[o + 7] - oy, cz = v[o + 8] - oz;
                vol += ax * (by * cz - bz * cy) - ay * (bx * cz - bz * cx) + az * (bx * cy - by * cx);
            }
            if (vol >= 0.0) return;

            for (int o = start; o < end; o += 9)
            {
                for (int k = 0; k < 3; k++)
                {
                    double tmp = v[o + 3 + k];
                    v[o + 3 + k] = v[o + 6 + k];
                    v[o + 6 + k] = tmp;
                }
            }
        }

        private static int Collect(GeometryElement ge, List<double> verts, Transform xf)
        {
            int count = 0;
            foreach (GeometryObject go in ge)
            {
                var solid = go as Solid;
                if (solid != null)
                {
                    if (solid.Faces.Size == 0) continue;
                    int solidStart = verts.Count;
                    foreach (Face face in solid.Faces)
                    {
                        Mesh mesh = null;
                        try { mesh = face.Triangulate(); } catch { }
                        if (mesh == null) continue;

                        // Il segno della distanza viene dalla normale del triangolo, ma Face.Triangulate()
                        // non garantisce che l'ordine dei vertici segua la normale esterna della faccia
                        // (dipende da OrientationMatchesSurfaceOrientation). Ogni triangolo viene quindi
                        // riorientato sulla normale esterna: positivo = fuori dal solido, davanti alla superficie.
                        var planar = face as PlanarFace;
                        XYZ planarNormal = null;
                        if (planar != null)
                        {
                            try { planarNormal = planar.FaceNormal; } catch { }
                        }

                        // voce 332: sulle facce curve la normale esterna si chiedeva a Revit per ogni triangolo (Project e
                        // ComputeNormal: lento, e su modelli grandi teneva Revit fermo decine di secondi). La triangolazione
                        // di una faccia ha un verso unico: si decide una volta sul triangolo piu' grande dei primi 16.
                        int faceFlip = 0;   // 0 = da decidere per triangolo (come prima), 1 = non girare, 2 = girare
                        if (planarNormal == null && !AdvancedSettings.Current.NoFaceNormalOnce && mesh.NumTriangles > 1)
                        {
                            int best = -1; double bestA = 0;
                            for (int i = 0; i < mesh.NumTriangles && i < 16; i++)
                            {
                                MeshTriangle t = mesh.get_Triangle(i);
                                double ar = (t.get_Vertex(1) - t.get_Vertex(0)).CrossProduct(t.get_Vertex(2) - t.get_Vertex(0)).GetLength();
                                if (ar > bestA) { bestA = ar; best = i; }
                            }
                            if (best >= 0 && bestA > 1e-12)
                            {
                                // voce 333: il verso si controlla sul triangolo piu' grande, sul primo e sull'ultimo; se non sono
                                // d'accordo (o uno non si puo' calcolare) la faccia torna al controllo per ogni triangolo
                                int[] probe = { best, 0, mesh.NumTriangles - 1 };
                                int agreed = 0, vote = 0;
                                foreach (int pi in probe)
                                {
                                    MeshTriangle t = mesh.get_Triangle(pi);
                                    XYZ a = t.get_Vertex(0), b = t.get_Vertex(1), c = t.get_Vertex(2);
                                    if ((b - a).CrossProduct(c - a).GetLength() <= 1e-12) { agreed = -1; break; }
                                    XYZ n = CurvedFaceNormal(face, a, b, c);
                                    if (n == null) { agreed = -1; break; }
                                    if (xf != null) { a = xf.OfPoint(a); b = xf.OfPoint(b); c = xf.OfPoint(c); n = xf.OfVector(n); }
                                    int v = (b - a).CrossProduct(c - a).DotProduct(n) < 0.0 ? 2 : 1;
                                    if (vote == 0) vote = v; else if (v != vote) { agreed = -1; break; }
                                    agreed++;
                                }
                                if (agreed > 0) { faceFlip = vote; FaceOnce++; } else FaceMixed++;
                            }
                        }

                        for (int i = 0; i < mesh.NumTriangles; i++)
                        {
                            MeshTriangle t = mesh.get_Triangle(i);
                            XYZ a = t.get_Vertex(0), b = t.get_Vertex(1), c = t.get_Vertex(2);

                            if (faceFlip != 0)
                            {
                                if (xf != null) { a = xf.OfPoint(a); b = xf.OfPoint(b); c = xf.OfPoint(c); }
                                if (faceFlip == 2) { XYZ tmp2 = b; b = c; c = tmp2; }
                                verts.Add(a.X); verts.Add(a.Y); verts.Add(a.Z);
                                verts.Add(b.X); verts.Add(b.Y); verts.Add(b.Z);
                                verts.Add(c.X); verts.Add(c.Y); verts.Add(c.Z);
                                count++;
                                continue;
                            }

                            XYZ outward = planarNormal ?? CurvedFaceNormal(face, a, b, c);

                            if (xf != null)
                            {
                                a = xf.OfPoint(a); b = xf.OfPoint(b); c = xf.OfPoint(c);
                                if (outward != null) outward = xf.OfVector(outward);
                            }

                            if (outward != null && (b - a).CrossProduct(c - a).DotProduct(outward) < 0.0)
                            {
                                XYZ tmp = b; b = c; c = tmp;
                            }

                            verts.Add(a.X); verts.Add(a.Y); verts.Add(a.Z);
                            verts.Add(b.X); verts.Add(b.Y); verts.Add(b.Z);
                            verts.Add(c.X); verts.Add(c.Y); verts.Add(c.Z);
                            count++;
                        }
                    }
                    OrientOutward(verts, solidStart);
                    continue;
                }

                var inst = go as GeometryInstance;
                if (inst != null)
                {
                    // già trasformata nelle coordinate del documento (progetto o link)
                    GeometryElement sub = null;
                    try { sub = inst.GetInstanceGeometry(); } catch { }
                    if (sub != null) count += Collect(sub, verts, xf);
                    continue;
                }

                var nested = go as GeometryElement;
                if (nested != null) count += Collect(nested, verts, xf);
            }
            return count;
        }
    }
}
