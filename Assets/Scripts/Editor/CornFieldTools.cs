using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

// Builds Environment/Vegetation/CornField in Prototype_World: a big, dense, drive-through corn field
// drawn by CornFieldRenderer (GPU instancing, no colliders) from baked CornFieldData, with dirt lanes,
// wind sway (Assets/Shaders/CornWindShader.shadergraph = SimpleWindShader with shadows on) and the
// field's dirt painted onto the terrain. The original field is kept, disabled, as CornField_Old.
// Menu: tools/Corn Field/Survey Surroundings, Plan Big Field (dry run), Build Big Field,
//       Apply Wind Material, Snapshot. Report: Temp/CornField.txt
public static class CornFieldTools
{
    const string FieldName = "CornField";
    const string SourcePrefab = "Assets/Cartoon_Farm_Crops/Prefabs/Standard/Corn_Plant.prefab";
    const string AlbedoPath = "Assets/Cartoon_Farm_Crops/Textures/Cartoon_Farm_Crops_Corn_Plant_Albedo.png";
    const string MaterialPath = "Assets/Cartoon_Farm_Crops/Materials/Corn_Plant_Wind.mat";

    const int Seed = 1234;

    // ASCII map (4 m cells) of the area around the field: R road, F fence, # other object,
    // c corn, otherwise the dominant terrain layer's first letter (lower case). Plus a fence list.
    [MenuItem("tools/Corn Field/Survey Surroundings")]
    public static string Survey()
    {
        const float x0 = 330f, x1 = 740f, z0 = 640f, z1 = 1000f, cell = 6f;
        int nx = Mathf.CeilToInt((x1 - x0) / cell), nz = Mathf.CeilToInt((z1 - z0) / cell);
        var map = new char[nx, nz];
        var terrain = Terrain.activeTerrain;
        var td = terrain.terrainData;
        var layers = td.terrainLayers;
        var alpha = td.GetAlphamaps(0, 0, td.alphamapWidth, td.alphamapHeight);
        var tp = terrain.transform.position;
        for (int ix = 0; ix < nx; ix++)
            for (int iz = 0; iz < nz; iz++)
            {
                float x = x0 + (ix + 0.5f) * cell, z = z0 + (iz + 0.5f) * cell;
                int ax = Mathf.Clamp(Mathf.FloorToInt((x - tp.x) / td.size.x * td.alphamapWidth), 0, td.alphamapWidth - 1);
                int az = Mathf.Clamp(Mathf.FloorToInt((z - tp.z) / td.size.z * td.alphamapHeight), 0, td.alphamapHeight - 1);
                int best = 0;
                for (int l = 1; l < layers.Length; l++) if (alpha[az, ax, l] > alpha[az, ax, best]) best = l;
                map[ix, iz] = char.ToLowerInvariant(layers[best] ? layers[best].name[0] : '?');
            }

        var sb = new StringBuilder();
        sb.AppendLine("layers: " + string.Join(", ", layers.Select((l, i) => $"{i}={(l ? l.name : "null")}")));
        var fences = new Dictionary<Transform, Bounds>();
        var road = GameObject.Find("Road Network");
        foreach (var r in Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None))
        {
            if (!(r is MeshRenderer) || !r.enabled) continue;
            var bb = r.bounds;
            if (bb.max.x < x0 || bb.min.x > x1 || bb.max.z < z0 || bb.min.z > z1) continue;
            bool isRoad = road && r.transform.IsChildOf(road.transform);
            bool isCorn = IsCorn(r.transform);
            bool isFence = r.name.ToLowerInvariant().Contains("fence") || (r.transform.parent && r.transform.parent.name.ToLowerInvariant().Contains("fence"));
            if (r.GetComponent<Terrain>()) continue;
            if (!isRoad && (bb.size.x > 60f || bb.size.z > 60f)) continue; // sky domes, clouds, water planes
            char mark = isRoad ? 'R' : isCorn ? 'c' : isFence ? 'F' : '#';
            if (isFence)
            {
                var root = r.transform.parent ? r.transform.parent : r.transform;
                fences[root] = fences.TryGetValue(root, out var fb) ? Enc(fb, bb) : bb;
            }
            if (isRoad)
            {
                var mf = r.GetComponent<MeshFilter>();
                if (mf == null || mf.sharedMesh == null) continue;
                var v = mf.sharedMesh.vertices; var tr = mf.sharedMesh.triangles; var m = r.transform.localToWorldMatrix;
                for (int i = 0; i < tr.Length; i += 3)
                {
                    Vector3 a = m.MultiplyPoint3x4(v[tr[i]]), b2 = m.MultiplyPoint3x4(v[tr[i + 1]]), c = m.MultiplyPoint3x4(v[tr[i + 2]]);
                    // sample the triangle densely enough for 4 m cells
                    for (float s = 0; s <= 1f; s += 0.2f)
                        for (float t = 0; t <= 1f - s; t += 0.2f)
                            Mark(map, a + (b2 - a) * s + (c - a) * t, x0, z0, cell, 'R');
                }
                continue;
            }
            for (float x = bb.min.x; x <= bb.max.x; x += cell * 0.5f)
                for (float z = bb.min.z; z <= bb.max.z; z += cell * 0.5f)
                    Mark(map, new Vector3(x, 0, z), x0, z0, cell, mark);
        }
        foreach (var kv in fences)
            sb.AppendLine($"fence {Path(kv.Key)} children={kv.Key.childCount} min=({kv.Value.min.x:F0},{kv.Value.min.z:F0}) max=({kv.Value.max.x:F0},{kv.Value.max.z:F0})");
        sb.AppendLine($"map x {x0}..{x1} left->right, z {z1} (top) .. {z0} (bottom), {cell} m cells");
        for (int iz = nz - 1; iz >= 0; iz--)
        {
            sb.Append($"{z0 + iz * cell,4:F0} ");
            for (int ix = 0; ix < nx; ix++) sb.Append(map[ix, iz]);
            sb.AppendLine();
        }
        return Report(sb.ToString());
    }

    static Bounds Enc(Bounds a, Bounds b) { a.Encapsulate(b); return a; }

    static void Mark(char[,] map, Vector3 p, float x0, float z0, float cell, char c)
    {
        int ix = Mathf.FloorToInt((p.x - x0) / cell), iz = Mathf.FloorToInt((p.z - z0) / cell);
        if (ix < 0 || iz < 0 || ix >= map.GetLength(0) || iz >= map.GetLength(1)) return;
        char cur = map[ix, iz];
        // priority: R > F > # > c > terrain
        string order = "RF#c";
        int pc = order.IndexOf(c), pcur = order.IndexOf(cur);
        if (pcur < 0 || (pc >= 0 && pc < pcur)) map[ix, iz] = c;
    }

    // Renders (overview, entrance, inside, edge) to Temp/CornField_<time>_*.png and reports what each view costs.
    [MenuItem("tools/Corn Field/Snapshot")]
    public static void Snapshot()
    {
        string stamp = System.DateTime.Now.ToString("HHmmss");
        TerrainTreeTools.SnapshotGround(469.8f, 694f, 0f, 2.2f, $"Temp/CornField_{stamp}_entrance.png");
        var cr = Object.FindFirstObjectByType<CornFieldRenderer>();
        if (cr == null) return;
        var sb = new StringBuilder();
        void Measure(string label, Vector3 pos, float yaw)
        {
            TerrainTreeTools.SnapshotGround(pos.x, pos.z, yaw, pos.y, $"Temp/CornField_{stamp}_{label}.png");
            sb.AppendLine($"{label}: {cr.LastInstances} stalks, {cr.LastTriangles / 1000}k tris + shadows {cr.LastShadowTriangles / 1000}k tris");
        }
        Measure("inside", new Vector3(500f, 1.7f, 790f), 0f);
        Measure("edgeLookingIn", new Vector3(500f, 2.2f, 690f), 0f);
        // overview cost (Snapshot() camera): render again to read the counters
        TerrainTreeTools.Snapshot(500f, 1f, 790f, 150f, $"Temp/CornField_{stamp}_overview.png");
        sb.AppendLine($"overview: {cr.LastInstances} stalks, {cr.LastTriangles / 1000}k tris + shadows {cr.LastShadowTriangles / 1000}k tris (field total {cr.PlantCount})");
        Report(sb.ToString());
    }

    // Re-applies the wind material settings without touching the placed plants.
    [MenuItem("tools/Corn Field/Apply Wind Material")]
    public static string ApplyMaterial()
    {
        var mat = EnsureMaterial();
        AssetDatabase.SaveAssets();
        return Report(mat ? $"Updated {MaterialPath} (shader {mat.shader.name})" : "Material setup failed - see Console.");
    }

    // Copy of SimpleWindShader with cast/receive shadows switched on (the original has both off).
    const string ShaderName = "Shader Graphs/CornWindShader";

    static Material EnsureMaterial()
    {
        var albedo = AssetDatabase.LoadAssetAtPath<Texture2D>(AlbedoPath);
        var shader = Shader.Find(ShaderName);
        if (albedo == null || shader == null)
        {
            Debug.LogError($"[CornFieldTools] missing: albedo={albedo} shader={shader}");
            return null;
        }

        var mat = AssetDatabase.LoadAssetAtPath<Material>(MaterialPath);
        if (mat == null)
        {
            mat = new Material(shader);
            AssetDatabase.CreateAsset(mat, MaterialPath);
        }
        mat.shader = shader;
        mat.SetTexture("_Base_Texture", albedo);
        mat.SetFloat("_Wind_Speed", 1.3f);     // gentle rolling, not flapping
        mat.SetFloat("_Wind_Strength", 0.18f); // top sways ~0.15 m sideways
        mat.SetFloat("_Wind_Scale", 0.35f);    // gust waves ~ a few metres wide across the field
        mat.SetVector("_Wind_Direction", new Vector4(1f, 0.3f, 0f, 0f));
        mat.enableInstancing = true;
        EditorUtility.SetDirty(mat);
        return mat;
    }

    // ── Big instanced corn maze (CornFieldRenderer) ─────────────────────────────────────────

    // Footprint (136 x 182 m): from the west road (x~430) east past the old east road, and from the
    // south road (z~697) north to just short of the northern road (z~898). The old east road and its
    // curve run through it and simply become extra cuts through the maze.
    static readonly Rect BigField = Rect.MinMaxRect(432f, 699f, 568f, 881f);
    const float BigRowSpacing = 1.2f;    // rows run north-south
    const float BigPlantSpacing = 0.7f;  // stalks within a row
    const float BigJitter = 0.15f;
    static readonly Vector2 BigHeight = new Vector2(1.25f, 1.55f); // 2.9-3.6 m: a wall of corn
    static readonly Vector2 BigWidth = new Vector2(1.05f, 1.3f);
    const float BigRoadClearance = 2f;
    const float EdgeFeather = 1.5f;      // ragged field edge instead of a ruler line

    // Maze
    const int MazeCols = 9, MazeRows = 13;  // ~15 x 14 m cells
    const float CorridorWidth = 5f;         // truck is ~2 m wide
    const float BraidChance = 0.18f;        // extra openings -> loops, fewer dead ends
    const float ClearingRadius = 9f;        // open space in the middle
    // Exits (cell index on that side): plenty, on every side, so it's never a trap.
    static readonly int[] ExitsSouth = { 2, 6 }, ExitsNorth = { 1, 7 }, ExitsWest = { 3, 9 }, ExitsEast = { 5, 10 };

    const string DataPath = "Assets/Scenes/Prototype/CornFieldData.asset";
    const string LodMeshPath = "Assets/Cartoon_Farm_Crops/Meshes/Corn_Plant_LOD1.asset";

    [MenuItem("tools/Corn Field/Plan Big Field (dry run)")]
    public static string PlanBig() => BuildBig(false);

    [MenuItem("tools/Corn Field/Build Big Field")]
    public static string BuildBigField() => BuildBig(true);

    static string BuildBig(bool apply)
    {
        var terrain = Terrain.activeTerrain;
        var src = AssetDatabase.LoadAssetAtPath<GameObject>(SourcePrefab);
        var nearMesh = src ? src.GetComponent<MeshFilter>()?.sharedMesh : null;
        if (terrain == null || nearMesh == null) return Report($"missing terrain={terrain} nearMesh={nearMesh}");

        var sb = new StringBuilder();
        var roadMask = RoadMask(BigField, 0.5f, BigRoadClearance, out int roadCells);
        var corridors = BuildMaze(out int deadEnds, out int loops);

        // Plain scenery props standing inside the footprint get removed - corn would grow through them.
        // Anything with gameplay scripts (coins, spawn points, triggers...) is kept.
        var toRemove = new HashSet<GameObject>();
        var kept = new HashSet<GameObject>();
        var road = GameObject.Find("Road Network");
        foreach (var r in Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None))
        {
            if (!r.enabled || r.GetComponent<Terrain>() || IsCorn(r.transform)) continue;
            if (road && r.transform.IsChildOf(road.transform)) continue;
            var b = r.bounds;
            if (b.size.x > 30f || b.size.z > 30f) continue;
            if (!BigField.Contains(new Vector2(b.center.x, b.center.z))) continue;
            var root = PrefabUtility.GetOutermostPrefabInstanceRoot(r.gameObject) ?? r.gameObject;
            if (IsPureProp(root)) toRemove.Add(root); else kept.Add(root);
        }

        // Plant layout.
        var rng = new System.Random(Seed);
        float R() => (float)rng.NextDouble();
        var positions = new List<Vector4>();
        var shapes = new List<Vector4>();
        float ty = terrain.transform.position.y;
        var center = BigField.center;
        int laneSkips = 0, roadSkips = 0;
        for (float x = BigField.xMin; x <= BigField.xMax; x += BigRowSpacing)
            for (float z = BigField.yMin + R() * BigPlantSpacing; z <= BigField.yMax; z += BigPlantSpacing)
            {
                float px = x + (R() * 2f - 1f) * BigJitter, pz = z + (R() * 2f - 1f) * BigJitter;
                var q = new Vector2(px, pz);
                // Ragged edges: drop plants near the outline with increasing probability.
                float edge = Mathf.Min(px - BigField.xMin, BigField.xMax - px, pz - BigField.yMin, BigField.yMax - pz);
                if (edge < EdgeFeather && R() > edge / EdgeFeather) continue;
                // Corridors and the middle clearing, with a slightly ragged corn line along them.
                float open = Mathf.Min(DistanceToCorridors(q, corridors) - CorridorWidth * 0.5f, Vector2.Distance(q, center) - ClearingRadius);
                if (open < 0f || (open < 0.6f && R() < 0.5f)) { laneSkips++; continue; }
                if (InMask(roadMask, BigField, 0.5f, px, pz)) { roadSkips++; continue; }
                if (NearKept(q, kept)) { laneSkips++; continue; }
                var p = new Vector3(px, 0f, pz);
                p.y = terrain.SampleHeight(p) + ty - 0.05f;
                positions.Add(new Vector4(p.x, p.y, p.z, R() * 360f));
                shapes.Add(new Vector4(Mathf.Lerp(BigWidth.x, BigWidth.y, R()), Mathf.Lerp(BigHeight.x, BigHeight.y, R()), (R() * 2f - 1f) * 4f, (R() * 2f - 1f) * 4f));
            }

        sb.Insert(0, $"{(apply ? "BUILD" : "PLAN")} corn maze {BigField.xMin}-{BigField.xMax} x {BigField.yMin}-{BigField.yMax} ({BigField.width:F0}x{BigField.height:F0} m): " +
                     $"{positions.Count} plants, open/lane skipped {laneSkips}, road skipped {roadSkips} (road cells {roadCells})\n" +
                     $"  maze {MazeCols}x{MazeRows} cells, {corridors.Count} corridor segments, {deadEnds} dead ends, {loops} extra loops, " +
                     $"{ExitsSouth.Length + ExitsNorth.Length + ExitsWest.Length + ExitsEast.Length} exits\n" +
                     $"  remove {toRemove.Count} plain props inside footprint; keep {kept.Count} gameplay objects\n");
        foreach (var g in toRemove.GroupBy(o => System.Text.RegularExpressions.Regex.Replace(o.name, @"[\s\d()]+$", "")).OrderByDescending(g => g.Count()))
            sb.AppendLine($"    remove {g.Count()} x {g.Key} e.g. {Path(g.First().transform)}");
        foreach (var k in kept) sb.AppendLine($"    keep {Path(k.transform)} [{string.Join(",", k.GetComponentsInChildren<MonoBehaviour>(true).Select(m => m ? m.GetType().Name : "missing").Distinct())}]");
        if (!apply) return Report(sb.ToString());

        // ── Apply ──
        Undo.IncrementCurrentGroup();
        int group = Undo.GetCurrentGroup();

        var fence = GameObject.Find("Environment/Structures/Fence_North");
        if (fence) Undo.DestroyObjectImmediate(fence);
        foreach (var o in toRemove) if (o) Undo.DestroyObjectImmediate(o);

        // Replace the current field; the original GameObject field stays as CornField_Old.
        var parent = GameObject.Find("Environment/Vegetation")?.transform;
        foreach (Transform t in parent.Cast<Transform>().ToArray())
            if (t.name == FieldName) Undo.DestroyObjectImmediate(t.gameObject);

        var data = AssetDatabase.LoadAssetAtPath<CornFieldData>(DataPath);
        if (data == null) { data = ScriptableObject.CreateInstance<CornFieldData>(); AssetDatabase.CreateAsset(data, DataPath); }
        Undo.RecordObject(data, "Build Corn Maze");
        data.positions = positions.ToArray();
        data.shapes = shapes.ToArray();
        data.version++;
        EditorUtility.SetDirty(data);

        var go = new GameObject(FieldName);
        Undo.RegisterCreatedObjectUndo(go, "Build Corn Maze");
        go.transform.SetParent(parent, false);
        var cr = go.AddComponent<CornFieldRenderer>();
        cr.data = data;
        cr.mesh = nearMesh;
        cr.lodMesh = EnsureLodMesh(nearMesh, sb);
        cr.material = EnsureMaterial();

        PaintFieldDirt(terrain, sb);

        Undo.CollapseUndoOperations(group);
        EditorSceneManager.MarkSceneDirty(go.scene);
        AssetDatabase.SaveAssets();
        return Report(sb.ToString());
    }

    // Perfect maze (recursive backtracker) on a MazeCols x MazeRows grid, then "braided" with extra
    // openings so there are loops and few dead ends, plus exit corridors out through every side.
    // Returns corridor centre-line segments in world XZ.
    static List<(Vector2 a, Vector2 b)> BuildMaze(out int deadEnds, out int loops)
    {
        var rng = new System.Random(Seed + 7);
        float cw = BigField.width / MazeCols, ch = BigField.height / MazeRows;
        Vector2 C(int i, int j) => new Vector2(BigField.xMin + (i + 0.5f) * cw, BigField.yMin + (j + 0.5f) * ch);

        var open = new HashSet<(int, int, int, int)>();
        void Link(int i, int j, int k, int l) { open.Add((i, j, k, l)); open.Add((k, l, i, j)); }
        bool Linked(int i, int j, int k, int l) => open.Contains((i, j, k, l));
        var dirs = new[] { (1, 0), (-1, 0), (0, 1), (0, -1) };

        var seen = new bool[MazeCols, MazeRows];
        var stack = new Stack<(int, int)>();
        stack.Push((MazeCols / 2, MazeRows / 2));
        seen[MazeCols / 2, MazeRows / 2] = true;
        while (stack.Count > 0)
        {
            var (i, j) = stack.Peek();
            var options = dirs.Select(d => (i + d.Item1, j + d.Item2))
                              .Where(n => n.Item1 >= 0 && n.Item2 >= 0 && n.Item1 < MazeCols && n.Item2 < MazeRows && !seen[n.Item1, n.Item2]).ToList();
            if (options.Count == 0) { stack.Pop(); continue; }
            var (ni, nj) = options[rng.Next(options.Count)];
            Link(i, j, ni, nj);
            seen[ni, nj] = true;
            stack.Push((ni, nj));
        }

        // Braid: knock out extra walls, preferring dead ends.
        loops = 0;
        for (int i = 0; i < MazeCols; i++)
            for (int j = 0; j < MazeRows; j++)
            {
                int degree = dirs.Count(d => Linked(i, j, i + d.Item1, j + d.Item2));
                double chance = degree == 1 ? BraidChance * 2.5 : BraidChance * 0.5;
                if (rng.NextDouble() > chance) continue;
                var closed = dirs.Select(d => (i + d.Item1, j + d.Item2))
                                 .Where(n => n.Item1 >= 0 && n.Item2 >= 0 && n.Item1 < MazeCols && n.Item2 < MazeRows && !Linked(i, j, n.Item1, n.Item2)).ToList();
                if (closed.Count == 0) continue;
                var (ni, nj) = closed[rng.Next(closed.Count)];
                Link(i, j, ni, nj);
                loops++;
            }

        deadEnds = 0;
        for (int i = 0; i < MazeCols; i++)
            for (int j = 0; j < MazeRows; j++)
                if (dirs.Count(d => Linked(i, j, i + d.Item1, j + d.Item2)) == 1) deadEnds++;

        var segs = new List<(Vector2, Vector2)>();
        foreach (var (i, j, k, l) in open)
            if (i < k || (i == k && j < l)) segs.Add((C(i, j), C(k, l)));

        const float outside = 4f;
        foreach (int i in ExitsSouth) segs.Add((C(i, 0), new Vector2(C(i, 0).x, BigField.yMin - outside)));
        foreach (int i in ExitsNorth) segs.Add((C(i, MazeRows - 1), new Vector2(C(i, MazeRows - 1).x, BigField.yMax + outside)));
        foreach (int j in ExitsWest) segs.Add((C(0, j), new Vector2(BigField.xMin - outside, C(0, j).y)));
        foreach (int j in ExitsEast) segs.Add((C(MazeCols - 1, j), new Vector2(BigField.xMax + outside, C(MazeCols - 1, j).y)));
        return segs;
    }

    static float DistanceToCorridors(Vector2 p, List<(Vector2 a, Vector2 b)> segs)
    {
        float best = float.MaxValue;
        foreach (var (a, b) in segs)
        {
            var ab = b - a;
            float t = Mathf.Clamp01(Vector2.Dot(p - a, ab) / Mathf.Max(ab.sqrMagnitude, 1e-4f));
            best = Mathf.Min(best, Vector2.Distance(p, a + ab * t));
        }
        return best;
    }

    // Only scenery (meshes, colliders, LODs) - never anything carrying a gameplay script.
    static bool IsPureProp(GameObject root)
    {
        foreach (var c in root.GetComponentsInChildren<Component>(true))
        {
            if (c == null) return false; // missing script: leave it alone
            if (c is Transform || c is MeshFilter || c is MeshRenderer || c is Collider || c is LODGroup) continue;
            return false;
        }
        return true;
    }

    static bool NearKept(Vector2 p, HashSet<GameObject> kept)
    {
        foreach (var k in kept)
            if (k && Vector2.Distance(p, new Vector2(k.transform.position.x, k.transform.position.z)) < 1.5f) return true;
        return false;
    }

    // Distance LOD: the corn mesh's largest triangles (the big leaf blades) with their original UVs -
    // the same silhouette and texture from a distance for a fraction of the triangles.
    static Mesh EnsureLodMesh(Mesh src, StringBuilder sb)
    {
        var verts = src.vertices; var uvs = src.uv; var normals = src.normals; var tris = src.triangles;
        int n = tris.Length / 3;
        var order = Enumerable.Range(0, n).Select(t =>
        {
            Vector3 a = verts[tris[t * 3]], b = verts[tris[t * 3 + 1]], c = verts[tris[t * 3 + 2]];
            return (t, area: Vector3.Cross(b - a, c - a).magnitude * 0.5f);
        }).OrderByDescending(x => x.area).ToList();
        float total = order.Sum(x => x.area), acc = 0f;
        var keep = new List<int>();
        foreach (var (t, area) in order)
        {
            keep.Add(t); acc += area;
            if (acc >= total * 0.8f) break;
        }

        var map = new Dictionary<int, int>();
        var nv = new List<Vector3>(); var nuv = new List<Vector2>(); var nn = new List<Vector3>(); var nt = new List<int>();
        foreach (int t in keep)
            for (int k = 0; k < 3; k++)
            {
                int vi = tris[t * 3 + k];
                if (!map.TryGetValue(vi, out int ni))
                {
                    ni = nv.Count; map[vi] = ni;
                    nv.Add(verts[vi]);
                    if (uvs.Length > vi) nuv.Add(uvs[vi]);
                    if (normals.Length > vi) nn.Add(normals[vi]);
                }
                nt.Add(ni);
            }

        var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(LodMeshPath);
        bool created = mesh == null;
        if (created) mesh = new Mesh { name = "Corn_Plant_LOD1" };
        mesh.Clear();
        mesh.SetVertices(nv);
        if (nuv.Count == nv.Count) mesh.SetUVs(0, nuv);
        if (nn.Count == nv.Count) mesh.SetNormals(nn); else mesh.RecalculateNormals();
        mesh.SetTriangles(nt, 0);
        mesh.bounds = src.bounds;
        if (created) AssetDatabase.CreateAsset(mesh, LodMeshPath); else EditorUtility.SetDirty(mesh);
        sb.AppendLine($"  LOD mesh: {keep.Count}/{n} triangles (80% of leaf area) -> {LodMeshPath}");
        return mesh;
    }

    // Paints the field's dirt layer (whatever the old field stood on) under the new footprint.
    static void PaintFieldDirt(Terrain terrain, StringBuilder sb)
    {
        var td = terrain.terrainData;
        var tp = terrain.transform.position;
        int aw = td.alphamapWidth, ah = td.alphamapHeight;
        Vector2 ToA(float x, float z) => new Vector2((x - tp.x) / td.size.x * aw, (z - tp.z) / td.size.z * ah);

        // Dirt layer = dominant layer at the middle of the original field.
        var c = ToA(466f, 710f);
        var sample = td.GetAlphamaps(Mathf.FloorToInt(c.x), Mathf.FloorToInt(c.y), 1, 1);
        int dirt = 0;
        for (int l = 1; l < td.alphamapLayers; l++) if (sample[0, 0, l] > sample[0, 0, dirt]) dirt = l;

        const float pad = 3f;
        var a0 = ToA(BigField.xMin - pad, BigField.yMin - pad);
        var a1 = ToA(BigField.xMax + pad, BigField.yMax + pad);
        int ax = Mathf.Max(0, Mathf.FloorToInt(a0.x)), az = Mathf.Max(0, Mathf.FloorToInt(a0.y));
        int w = Mathf.Min(aw, Mathf.CeilToInt(a1.x)) - ax, h = Mathf.Min(ah, Mathf.CeilToInt(a1.y)) - az;
        Undo.RegisterCompleteObjectUndo(td, "Paint Corn Field Dirt");
        var maps = td.GetAlphamaps(ax, az, w, h);
        int layers = td.alphamapLayers;
        for (int j = 0; j < h; j++)
            for (int i = 0; i < w; i++)
            {
                float x = tp.x + (ax + i + 0.5f) / aw * td.size.x, z = tp.z + (az + j + 0.5f) / ah * td.size.z;
                float edge = Mathf.Min(x - BigField.xMin, BigField.xMax - x, z - BigField.yMin, BigField.yMax - z);
                float noise = (Mathf.PerlinNoise(x * 0.15f, z * 0.15f) - 0.5f) * 2.5f;
                float wgt = Mathf.Clamp01((edge + pad * 0.5f + noise) / pad);
                if (wgt <= 0f) continue;
                for (int l = 0; l < layers; l++)
                    maps[j, i, l] = Mathf.Lerp(maps[j, i, l], l == dirt ? 1f : 0f, wgt);
            }
        td.SetAlphamaps(ax, az, maps);
        EditorUtility.SetDirty(td);
        sb.AppendLine($"  painted terrain layer {dirt} ({td.terrainLayers[dirt]?.name}) under the field");
    }

    // 1 = within `clearance` of a road mesh (roads are mostly visual-only, so colliders can't be used).
    static bool[,] RoadMask(Rect area, float cell, float clearance, out int count)
    {
        int nx = Mathf.CeilToInt(area.width / cell) + 1, nz = Mathf.CeilToInt(area.height / cell) + 1;
        var mask = new bool[nx, nz];
        count = 0;
        var road = GameObject.Find("Road Network");
        if (road == null) return mask;
        int rc = Mathf.CeilToInt(clearance / cell);
        foreach (var mf in road.GetComponentsInChildren<MeshFilter>())
        {
            var mr = mf.GetComponent<MeshRenderer>();
            if (mf.sharedMesh == null || mr == null || !mr.enabled) continue;
            var bb = mr.bounds;
            if (bb.max.x < area.xMin - clearance || bb.min.x > area.xMax + clearance || bb.max.z < area.yMin - clearance || bb.min.z > area.yMax + clearance) continue;
            var v = mf.sharedMesh.vertices; var tr = mf.sharedMesh.triangles; var m = mf.transform.localToWorldMatrix;
            for (int i = 0; i < tr.Length; i += 3)
            {
                Vector3 a = m.MultiplyPoint3x4(v[tr[i]]), b = m.MultiplyPoint3x4(v[tr[i + 1]]), c = m.MultiplyPoint3x4(v[tr[i + 2]]);
                float len = Mathf.Max((b - a).magnitude, (c - a).magnitude, (c - b).magnitude);
                int steps = Mathf.Max(1, Mathf.CeilToInt(len / (cell * 0.5f)));
                for (int s = 0; s <= steps; s++)
                    for (int t = 0; t <= steps - s; t++)
                    {
                        var p = a + (b - a) * (s / (float)steps) + (c - a) * (t / (float)steps);
                        int ix = Mathf.FloorToInt((p.x - area.xMin) / cell), iz = Mathf.FloorToInt((p.z - area.yMin) / cell);
                        for (int dx = -rc; dx <= rc; dx++)
                            for (int dz = -rc; dz <= rc; dz++)
                            {
                                int x = ix + dx, z = iz + dz;
                                if (x < 0 || z < 0 || x >= nx || z >= nz || mask[x, z]) continue;
                                if (dx * dx + dz * dz > rc * rc) continue;
                                mask[x, z] = true; count++;
                            }
                    }
            }
        }
        return mask;
    }

    static bool InMask(bool[,] mask, Rect area, float cell, float x, float z)
    {
        int ix = Mathf.FloorToInt((x - area.xMin) / cell), iz = Mathf.FloorToInt((z - area.yMin) / cell);
        return ix >= 0 && iz >= 0 && ix < mask.GetLength(0) && iz < mask.GetLength(1) && mask[ix, iz];
    }

    static bool IsCorn(Transform t)
    {
        for (; t != null; t = t.parent) if (t.name.StartsWith(FieldName)) return true;
        return false;
    }

    static Transform FindField() =>
        Object.FindObjectsByType<Transform>(FindObjectsSortMode.None).FirstOrDefault(t => t.name == FieldName && t.parent && t.parent.name == "Vegetation");

    static Bounds XZBounds(Transform[] ts)
    {
        var b = new Bounds(new Vector3(ts[0].position.x, 0, ts[0].position.z), Vector3.zero);
        foreach (var t in ts) b.Encapsulate(new Vector3(t.position.x, 0, t.position.z));
        return b;
    }

    static Vector2 XZ(Vector3 v) => new Vector2(v.x, v.z);
    static string Path(Transform t) => t.parent == null ? t.name : Path(t.parent) + "/" + t.name;

    static string Report(string msg)
    {
        Debug.Log("[CornFieldTools] " + msg);
        File.WriteAllText("Temp/CornField.txt", msg);
        return msg;
    }
}
