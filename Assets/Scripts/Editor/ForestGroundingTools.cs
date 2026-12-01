using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

// Finds vegetation in Prototype_World whose base hovers above the terrain (trees placed before the
// terrain was reshaped) and drops each one so its trunk sits slightly into the ground.
// Menu: tools/Terrain/Audit Floating Trees, tools/Terrain/Ground Floating Trees.
// Results are logged and written to Temp/ForestGrounding.txt.
public static class ForestGroundingTools
{
    const float FloatTolerance = 0.05f; // gaps smaller than this aren't visible
    const float Sink = 0.15f;           // how far into the ground a tree trunk ends up
    const float SmallSink = 0.03f;      // small plants (cactus, grass, corn) - just enough to touch
    const float MaxFix = 20f;           // bigger gaps are probably deliberate (on a rock/roof) - report only
    const float FootRadius = 0.6f;      // terrain is sampled around the base so slopes don't leave a gap downhill

    static readonly string[] Words = { "tree", "pine", "oak", "birch", "palm", "spruce", "fir", "maple", "conifer", "willow", "cactus", "bush", "stump", "log", "shrub", "plant", "fern" };

    [MenuItem("tools/Terrain/Audit Floating Trees")]
    public static string Audit() => Run(false);

    [MenuItem("tools/Terrain/Ground Floating Trees")]
    public static string Fix() => Run(true);

    // Eye-level render inside the forest (no scene changes), written to Temp/ForestSnapshot_<time>.png.
    [MenuItem("tools/Terrain/Snapshot Forest")]
    public static void SnapshotForest()
    {
        string path = $"Temp/ForestSnapshot_{System.DateTime.Now:HHmmss}.png";
        TerrainTreeTools.SnapshotGround(769.5f, 775.0f, 0f, 1.0f, path);
    }

    static string Run(bool apply)
    {
        var terrains = Object.FindObjectsByType<Terrain>(FindObjectsSortMode.None);
        if (terrains.Length == 0) return Report("No terrain in the open scene.");

        var sb = new StringBuilder();
        int checkedCount = 0, floating = 0, fixedCount = 0, skipped = 0, buried = 0;
        var byGroup = new Dictionary<string, int>();
        var byPrefab = new Dictionary<string, List<float>>();
        int withStump = 0;

        foreach (var root in FindVegetationRoots())
        {
            if (!TryBaseY(root, out float baseY, out Vector3 foot)) continue;
            var terrain = TerrainUnder(terrains, foot);
            if (terrain == null) continue;
            checkedCount++;

            float ground = LowestGround(terrain, foot);
            float gap = baseY - ground;

            if (gap < -1.5f) buried++;
            if (gap <= FloatTolerance) continue;

            floating++;
            string key = PrefabKey(root);
            if (!byPrefab.TryGetValue(key, out var st)) byPrefab[key] = st = new List<float>();
            st.Add(gap);
            if (HasStumpUnder(root)) withStump++;
            string group = GroupName(root);
            byGroup[group] = byGroup.TryGetValue(group, out int n) ? n + 1 : 1;

            if (gap > MaxFix)
            {
                skipped++;
                sb.AppendLine($"  SKIP gap={gap:F2}m {Path(root)}");
                continue;
            }
            if (floating <= 40) sb.AppendLine($"  gap={gap:F2}m {Path(root)}");

            if (apply)
            {
                Undo.RecordObject(root, "Ground Floating Trees");
                root.position += Vector3.down * (gap + (gap > 0.3f && !IsSmallPlant(root.name) ? Sink : SmallSink));
                PrefabUtility.RecordPrefabInstancePropertyModifications(root);
                fixedCount++;
            }
        }

        if (apply && fixedCount > 0)
            EditorSceneManager.MarkSceneDirty(UnityEngine.SceneManagement.SceneManager.GetActiveScene());

        var head = new StringBuilder();
        head.AppendLine($"{(apply ? "GROUND" : "AUDIT")}: checked={checkedCount} floating(>{FloatTolerance}m)={floating} fixed={fixedCount} skipped(>{MaxFix}m)={skipped} buried(>1.5m)={buried}");
        foreach (var kv in byGroup.OrderByDescending(k => k.Value)) head.AppendLine($"  group {kv.Key}: {kv.Value}");
        head.AppendLine($"  floating with a stump within 0.5m: {withStump}");
        foreach (var kv in byPrefab.OrderByDescending(k => k.Value.Count))
            head.AppendLine($"  prefab {kv.Key}: n={kv.Value.Count} gap min={kv.Value.Min():F2} median={kv.Value.OrderBy(x => x).ElementAt(kv.Value.Count / 2):F2} max={kv.Value.Max():F2}");
        return Report(head.ToString() + sb);
    }

    // Lowest point of the object's visible mesh (LOD0 only when there's a LODGroup), and where it is.
    static bool TryBaseY(Transform root, out float baseY, out Vector3 foot)
    {
        baseY = 0; foot = root.position;
        IEnumerable<Renderer> renderers = root.GetComponentsInChildren<Renderer>(false);
        var lod = root.GetComponentInChildren<LODGroup>();
        if (lod != null && lod.lodCount > 0)
        {
            var lod0 = lod.GetLODs()[0].renderers.Where(r => r != null).ToArray();
            if (lod0.Length > 0) renderers = lod0;
        }
        renderers = renderers.Where(r => r.enabled && (r is MeshRenderer || r is SkinnedMeshRenderer));
        if (!renderers.Any()) return false;

        // World-space lowest vertex is more accurate than AABB min for leaning or rotated meshes.
        float best = float.MaxValue; Vector3 bestPoint = root.position;
        foreach (var r in renderers)
        {
            var mf = r.GetComponent<MeshFilter>();
            var mesh = mf ? mf.sharedMesh : (r as SkinnedMeshRenderer)?.sharedMesh;
            if (mesh == null || !mesh.isReadable)
            {
                if (r.bounds.min.y < best) { best = r.bounds.min.y; bestPoint = new Vector3(r.bounds.center.x, r.bounds.min.y, r.bounds.center.z); }
                continue;
            }
            var m = r.transform.localToWorldMatrix;
            foreach (var v in mesh.vertices)
            {
                var w = m.MultiplyPoint3x4(v);
                if (w.y < best) { best = w.y; bestPoint = w; }
            }
        }
        baseY = best;
        // Use the pivot's XZ for upright trees (pivot is the trunk base); the lowest vertex for anything else.
        foot = Vector3.Distance(new Vector2(bestPoint.x, bestPoint.z), new Vector2(root.position.x, root.position.z)) < 3f
            ? root.position : bestPoint;
        return true;
    }

    static float LowestGround(Terrain t, Vector3 p)
    {
        float y0 = t.transform.position.y, min = float.MaxValue;
        for (int i = 0; i <= 8; i++)
        {
            Vector3 s = i == 0 ? p : p + Quaternion.Euler(0, i * 45f, 0) * Vector3.forward * FootRadius;
            min = Mathf.Min(min, t.SampleHeight(s) + y0);
        }
        return min;
    }

    static Terrain TerrainUnder(Terrain[] terrains, Vector3 p)
    {
        foreach (var t in terrains)
        {
            var o = t.transform.position; var s = t.terrainData.size;
            if (p.x >= o.x && p.x <= o.x + s.x && p.z >= o.z && p.z <= o.z + s.z) return t;
        }
        return null;
    }

    // Outermost prefab instance (or plain renderer object) under any "Vegetation" group whose name looks like a plant.
    static List<Transform> FindVegetationRoots()
    {
        var result = new HashSet<Transform>();
        foreach (var group in Object.FindObjectsByType<Transform>(FindObjectsSortMode.None).Where(t => t.name == "Vegetation"))
            foreach (var r in group.GetComponentsInChildren<Renderer>(false))
            {
                var rootGo = PrefabUtility.GetOutermostPrefabInstanceRoot(r.gameObject);
                var t = rootGo ? rootGo.transform : r.transform;
                if (!t.IsChildOf(group) || t == group) continue;
                if (IsPlant(t.name) || IsPlant(r.name)) result.Add(t);
            }
        return result.Where(t => !HasAncestorIn(t.parent, result)).ToList();
    }

    static bool HasAncestorIn(Transform t, HashSet<Transform> set)
    {
        for (; t != null; t = t.parent) if (set.Contains(t)) return true;
        return false;
    }

    static bool IsSmallPlant(string n)
    {
        n = n.ToLowerInvariant();
        return n.Contains("grass") || n.Contains("corn") || n.Contains("cactus") || n.Contains("fern") || n.Contains("bush");
    }

    static bool IsPlant(string n)
    {
        n = n.ToLowerInvariant();
        return Words.Any(w => n.Contains(w));
    }

    static string GroupName(Transform t)
    {
        for (var p = t.parent; p != null; p = p.parent)
            if (p.parent != null && p.parent.name == "Vegetation") return p.name;
        return t.parent ? t.parent.name : "(root)";
    }

    static string PrefabKey(Transform t)
    {
        var src = PrefabUtility.GetCorrespondingObjectFromOriginalSource(t.gameObject);
        return src ? System.IO.Path.GetFileNameWithoutExtension(AssetDatabase.GetAssetPath(src)) : "(no prefab) " + t.name;
    }

    static bool HasStumpUnder(Transform t)
    {
        if (t.parent == null) return false;
        foreach (Transform s in t.parent)
            if (s != t && s.name.ToLowerInvariant().Contains("stump") && Vector2.Distance(new Vector2(s.position.x, s.position.z), new Vector2(t.position.x, t.position.z)) < 0.5f)
                return true;
        return false;
    }

    static string Path(Transform t) => t.parent == null ? t.name : Path(t.parent) + "/" + t.name;

    static string Report(string msg)
    {
        Debug.Log("[ForestGroundingTools] " + msg);
        File.WriteAllText("Temp/ForestGrounding.txt", msg);
        return msg;
    }
}
