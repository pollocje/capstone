using UnityEngine;

/// <summary>Baked corn plant transforms for CornFieldRenderer (written by CornFieldTools).</summary>
public class CornFieldData : ScriptableObject
{
    /// <summary>xyz = world position, w = yaw in degrees.</summary>
    public Vector4[] positions;
    /// <summary>x = width scale, y = height scale, z = tilt X (deg), w = tilt Z (deg).</summary>
    public Vector4[] shapes;
    /// <summary>Bumped on every bake so renderers rebuild their tiles.</summary>
    public int version;
}
