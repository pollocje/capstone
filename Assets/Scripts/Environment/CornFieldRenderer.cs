using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Draws a big corn field with GPU instancing instead of thousands of GameObjects.
/// Plant transforms are baked into a CornFieldData asset (tools/Corn Field/Build Big Field).
/// Plants are grouped into square tiles; each tile is frustum-culled per camera and thinned out
/// with distance (fewer, wider stalks far away, which still reads as a solid mass of corn).
/// Nothing has a collider, so the truck and players pass straight through.
/// Purely visual and local - nothing here is networked.
/// </summary>
[ExecuteAlways]
public class CornFieldRenderer : MonoBehaviour
{
    public CornFieldData data;
    public Mesh mesh;
    [Tooltip("Cheaper mesh for the thinned-out mid/far tiers and for shadows (falls back to mesh).")]
    public Mesh lodMesh;
    public Material material;

    [Header("Distance thinning (m)")]
    [Tooltip("Every stalk is drawn closer than this.")]
    public float fullDetailDistance = 15f;
    [Tooltip("Between fullDetail and this, 1 in midKeep stalks is drawn with lodMesh (widened to fill the gaps).")]
    public float midDistance = 90f;
    [Tooltip("Tiles farther than this aren't drawn at all.")]
    public float drawDistance = 400f;
    [Range(1, 8)] public int midKeep = 1;
    [Range(1, 16)] public int farKeep = 2;
    [Tooltip("Only tiles closer than this cast shadows (from the thinned set).")]
    public float shadowDistance = 35f;
    public float tileSize = 8f;

    class Tile
    {
        public Bounds bounds;
        public Matrix4x4[] full, mid, far;
    }

    readonly List<Tile> _tiles = new List<Tile>();
    readonly Plane[] _planes = new Plane[6];
    CornFieldData _builtFrom;
    int _builtVersion = -1;
    int _builtKeys;

    void OnEnable()
    {
        RenderPipelineManager.beginCameraRendering += Draw;
        _builtVersion = -1;
    }

    void OnDisable() => RenderPipelineManager.beginCameraRendering -= Draw;

    void OnValidate() => _builtVersion = -1;

    int SettingsKey => midKeep * 100 + farKeep + Mathf.RoundToInt(tileSize) * 10000;

    void Build()
    {
        _tiles.Clear();
        _builtFrom = data;
        _builtVersion = data != null ? data.version : -1;
        _builtKeys = SettingsKey;
        if (data == null || data.positions == null || data.shapes == null) return;

        var byKey = new Dictionary<Vector2Int, List<int>>();
        for (int i = 0; i < data.positions.Length; i++)
        {
            Vector4 p = data.positions[i];
            var key = new Vector2Int(Mathf.FloorToInt(p.x / tileSize), Mathf.FloorToInt(p.z / tileSize));
            if (!byKey.TryGetValue(key, out var list)) byKey[key] = list = new List<int>();
            list.Add(i);
        }

        float h = mesh != null ? mesh.bounds.size.y * 1.7f : 5f;
        foreach (var kv in byKey)
        {
            // Deterministic shuffle so the thinned-out subsets are spread evenly over the tile.
            var idx = kv.Value;
            var rng = new System.Random(kv.Key.x * 73856093 ^ kv.Key.y * 19349663);
            for (int i = idx.Count - 1; i > 0; i--) { int j = rng.Next(i + 1); (idx[i], idx[j]) = (idx[j], idx[i]); }

            for (int start = 0; start < idx.Count; start += 1000) // instanced batch cap
            {
                int count = Mathf.Min(1000, idx.Count - start);
                var full = new Matrix4x4[count];
                var mid = new Matrix4x4[Mathf.Max(1, count / midKeep)];
                var far = new Matrix4x4[Mathf.Max(1, count / farKeep)];
                var b = new Bounds((Vector3)data.positions[idx[start]], Vector3.zero);
                for (int k = 0; k < count; k++)
                {
                    int i = idx[start + k];
                    full[k] = Plant(i, 1f);
                    if (k < mid.Length) mid[k] = Plant(i, Mathf.Sqrt(midKeep));
                    if (k < far.Length) far[k] = Plant(i, Mathf.Sqrt(farKeep));
                    b.Encapsulate((Vector3)data.positions[i]);
                }
                b.Expand(new Vector3(3f, 0f, 3f));
                b.max += Vector3.up * h;
                _tiles.Add(new Tile { bounds = b, full = full, mid = mid, far = far });
            }
        }
    }

    Matrix4x4 Plant(int i, float widen)
    {
        Vector4 p = data.positions[i];  // xyz = position, w = yaw
        Vector4 s = data.shapes[i];     // x = width, y = height, z/w = tilt
        return Matrix4x4.TRS(new Vector3(p.x, p.y, p.z), Quaternion.Euler(s.z, p.w, s.w), new Vector3(s.x * widen, s.y, s.x * widen));
    }

    void Draw(ScriptableRenderContext context, Camera cam)
    {
        if (data != _builtFrom || (data != null && data.version != _builtVersion) || _builtKeys != SettingsKey) Build();
        if (_tiles.Count == 0 || mesh == null || material == null) return;
        if (cam.cameraType == CameraType.Preview || cam.cameraType == CameraType.Reflection) return;
        if ((cam.cullingMask & (1 << gameObject.layer)) == 0) return;

        GeometryUtility.CalculateFrustumPlanes(cam, _planes);
        Vector3 eye = cam.transform.position;
        float full2 = fullDetailDistance * fullDetailDistance, mid2 = midDistance * midDistance;
        float draw2 = drawDistance * drawDistance, shadow2 = shadowDistance * shadowDistance;

        int drawn = 0, shadowed = 0;
        long tris = 0, shadowTris = 0;
        long fullTris = TriCount(mesh), lodTris = TriCount(Lod);
        foreach (var t in _tiles)
        {
            float d2 = t.bounds.SqrDistance(eye);
            if (d2 > draw2) continue;

            // What the camera sees: every stalk up close, thinned-out sets further away. No shadows here.
            if (GeometryUtility.TestPlanesAABB(_planes, t.bounds))
            {
                var batch = d2 <= full2 ? t.full : d2 <= mid2 ? t.mid : t.far;
                Graphics.RenderMeshInstanced(Params(cam, t, ShadowCastingMode.Off), d2 <= full2 ? mesh : Lod, 0, batch);
                drawn += batch.Length;
                tris += batch.Length * (d2 <= full2 ? fullTris : lodTris);
            }

            // Shadows come from the thinned (widened) set only - same dappled look for a fraction of the cost.
            // Enlarged test so tiles just off-screen still throw their shadows into view.
            if (d2 <= shadow2)
            {
                var test = t.bounds; test.Expand(8f);
                if (GeometryUtility.TestPlanesAABB(_planes, test))
                {
                    Graphics.RenderMeshInstanced(Params(cam, t, ShadowCastingMode.ShadowsOnly), Lod, 0, t.mid);
                    shadowed += t.mid.Length;
                    shadowTris += t.mid.Length * lodTris;
                }
            }
        }
        LastInstances = drawn;
        LastTriangles = tris;
        LastShadowTriangles = shadowTris;
        LastShadowInstances = shadowed;
    }

    Mesh Lod => lodMesh != null ? lodMesh : mesh;

    RenderParams Params(Camera cam, Tile t, ShadowCastingMode shadows) => new RenderParams(material)
    {
        camera = cam,
        worldBounds = t.bounds,
        layer = gameObject.layer,
        receiveShadows = true,
        shadowCastingMode = shadows,
    };

    /// <summary>Stalks submitted for the most recent camera (read by the editor tools / for tuning).</summary>
    public int LastInstances { get; private set; }
    public int LastShadowInstances { get; private set; }
    public long LastTriangles { get; private set; }
    public long LastShadowTriangles { get; private set; }

    readonly Dictionary<Mesh, long> _triCounts = new Dictionary<Mesh, long>();
    long TriCount(Mesh m)
    {
        if (m == null) return 0;
        if (!_triCounts.TryGetValue(m, out long n)) _triCounts[m] = n = (long)m.GetIndexCount(0) / 3;
        return n;
    }

    public int PlantCount => data != null && data.positions != null ? data.positions.Length : 0;
}
