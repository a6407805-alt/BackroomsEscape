using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using UnityEngine;

namespace Backrooms
{
    /// <summary>
    /// Loads custom "DUEL" v4 binary models (.bin / .bin.gz) exported from Blender (such as The Surveyor EVA astronaut),
    /// preserving all sub-part pivots (head@visor, hand.R@barrels, chest@lidar, limbs) and emissive/lit palette materials.
    /// </summary>
    public static class DuelModelLoader
    {
        public class ParsedModel
        {
            public readonly Dictionary<string, (Vector3 head, Vector3 tail)> Bones = new Dictionary<string, (Vector3, Vector3)>();
            public readonly List<Material> Materials = new List<Material>();
            public readonly List<(string partName, Mesh mesh, int[] matIndices)> Parts = new List<(string, Mesh, int[])>();
        }

        public class InstanceRig
        {
            public GameObject Root;
            public Transform VisorPivot;
            public Transform BarrelsPivot;
            public Transform LidarPivot;
            public Transform GunPart;
            public readonly List<Transform> LeftLegParts = new List<Transform>();
            public readonly List<Transform> RightLegParts = new List<Transform>();
            public readonly List<Transform> LeftArmParts = new List<Transform>();
            public readonly List<Transform> RightArmParts = new List<Transform>();
            public Vector3 VisorAxis = Vector3.right;
            public Vector3 BarrelAxis = Vector3.forward;
            public Vector3 LidarAxis = Vector3.up;
        }

        private static readonly Dictionary<string, ParsedModel> Cache = new Dictionary<string, ParsedModel>();

        public static ParsedModel Load(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            if (Cache.TryGetValue(path, out var cached)) return cached;

            try
            {
                using Stream raw = File.OpenRead(path);
                using Stream stream = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
                    ? (Stream)new GZipStream(raw, CompressionMode.Decompress)
                    : raw;
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                ms.Position = 0;

                using var br = new BinaryReader(ms, Encoding.UTF8);
                byte[] magic = br.ReadBytes(4);
                if (magic.Length != 4 || magic[0] != 'D' || magic[1] != 'U' || magic[2] != 'E' || magic[3] != 'L')
                {
                    Debug.LogWarning("[Backrooms] Invalid DUEL header in " + path);
                    return null;
                }
                int version = br.ReadInt32();
                if (version != 4)
                {
                    Debug.LogWarning($"[Backrooms] Unsupported DUEL version {version} in {path}");
                    return null;
                }

                var model = new ParsedModel();
                int boneCount = br.ReadInt32();
                for (int i = 0; i < boneCount; i++)
                {
                    string name = ReadStr(br);
                    Vector3 head = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    Vector3 tail = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    model.Bones[name] = (head, tail);
                }

                int palCount = br.ReadInt32();
                for (int i = 0; i < palCount; i++)
                {
                    float r = br.ReadSingle();
                    float g = br.ReadSingle();
                    float b = br.ReadSingle();
                    float emit = br.ReadSingle();
                    var col = new Color(r, g, b, 1f);
                    Material mat = emit > 0.05f
                        ? Mats.Emissive(col, emit)
                        : Mats.Lit(col, null, col.r < 0.08f && col.b > 0.1f ? 0.85f : 0.35f);
                    model.Materials.Add(mat);
                }

                int partCount = br.ReadInt32();
                for (int i = 0; i < partCount; i++)
                {
                    string partName = ReadStr(br);
                    int vertCount = br.ReadInt32();
                    if (vertCount <= 0) continue;

                    var verts = new Vector3[vertCount];
                    var norms = new Vector3[vertCount];
                    var submeshTris = new Dictionary<int, List<int>>();

                    for (int v = 0; v < vertCount; v++)
                    {
                        verts[v] = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                        norms[v] = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                        int pi = br.ReadInt32();
                        if ((v % 3) == 2)
                        {
                            if (!submeshTris.TryGetValue(pi, out var list))
                                submeshTris[pi] = list = new List<int>();
                            list.Add(v - 2);
                            list.Add(v - 1);
                            list.Add(v);
                        }
                    }

                    // Center part geometry around its bone pivot if present so procedural animations rotate cleanly
                    Vector3 pivot = Vector3.zero;
                    if (model.Bones.TryGetValue(partName, out var b))
                        pivot = b.head;
                    if (pivot != Vector3.zero)
                        for (int v = 0; v < vertCount; v++) verts[v] -= pivot;

                    var mesh = new Mesh
                    {
                        name = "DUEL_" + partName,
                        indexFormat = vertCount > 65000
                            ? UnityEngine.Rendering.IndexFormat.UInt32
                            : UnityEngine.Rendering.IndexFormat.UInt16
                    };
                    mesh.vertices = verts;
                    mesh.normals = norms;
                    mesh.subMeshCount = submeshTris.Count;

                    var usedMats = new int[submeshTris.Count];
                    int sm = 0;
                    foreach (var kv in submeshTris)
                    {
                        usedMats[sm] = kv.Key;
                        mesh.SetTriangles(kv.Value, sm, false);
                        sm++;
                    }
                    mesh.RecalculateBounds();
                    model.Parts.Add((partName, mesh, usedMats));
                }

                Cache[path] = model;
                Debug.Log($"[Backrooms] Loaded DUEL model '{Path.GetFileName(path)}': {model.Parts.Count} parts, {model.Materials.Count} materials.");
                return model;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Backrooms] Failed loading DUEL model {path}: {e.Message}");
                return null;
            }
        }

        public static InstanceRig Instantiate(string path, Transform parent, float targetHeight = 1.85f)
        {
            var model = Load(path);
            if (model == null || parent == null) return null;

            var root = new GameObject("DuelModel");
            root.transform.SetParent(parent, false);

            var rig = new InstanceRig { Root = root };

            // Measure height across all parts first so we scale cleanly to targetHeight
            float minY = float.MaxValue, maxY = float.MinValue;
            foreach (var (partName, mesh, _) in model.Parts)
            {
                Vector3 pivot = model.Bones.TryGetValue(partName, out var b) ? b.head : Vector3.zero;
                minY = Mathf.Min(minY, mesh.bounds.min.y + pivot.y);
                maxY = Mathf.Max(maxY, mesh.bounds.max.y + pivot.y);
            }
            float rawH = Mathf.Max(0.1f, maxY - minY);
            float scale = targetHeight / rawH;
            root.transform.localScale = Vector3.one * scale;
            root.transform.localPosition = new Vector3(0f, -minY * scale, 0f);

            foreach (var (partName, mesh, matIndices) in model.Parts)
            {
                var go = new GameObject(partName);
                go.transform.SetParent(root.transform, false);

                if (model.Bones.TryGetValue(partName, out var b))
                {
                    go.transform.localPosition = b.head;
                    Vector3 axis = (b.tail - b.head);
                    if (axis.sqrMagnitude > 1e-6f)
                    {
                        if (partName == "head@visor") rig.VisorAxis = axis.normalized;
                        else if (partName == "hand.R@barrels") rig.BarrelAxis = axis.normalized;
                        else if (partName == "chest@lidar") rig.LidarAxis = axis.normalized;
                    }
                }

                var mf = go.AddComponent<MeshFilter>();
                mf.sharedMesh = mesh;
                var mr = go.AddComponent<MeshRenderer>();
                var mats = new Material[matIndices.Length];
                for (int i = 0; i < matIndices.Length; i++)
                {
                    int idx = Mathf.Clamp(matIndices[i], 0, model.Materials.Count - 1);
                    mats[i] = model.Materials[idx];
                }
                mr.sharedMaterials = mats;
                mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;

                if (partName == "head@visor") rig.VisorPivot = go.transform;
                else if (partName == "hand.R@barrels") rig.BarrelsPivot = go.transform;
                else if (partName == "chest@lidar") rig.LidarPivot = go.transform;
                else if (partName == "hand.R") rig.GunPart = go.transform;
                else if (partName.Contains("thigh.L") || partName.Contains("shin.L") || partName.Contains("foot.L")) rig.LeftLegParts.Add(go.transform);
                else if (partName.Contains("thigh.R") || partName.Contains("shin.R") || partName.Contains("foot.R")) rig.RightLegParts.Add(go.transform);
                else if (partName.Contains("upper_arm.L") || partName.Contains("forearm.L") || partName.Contains("hand.L")) rig.LeftArmParts.Add(go.transform);
                else if (partName.Contains("upper_arm.R") || partName.Contains("forearm.R")) rig.RightArmParts.Add(go.transform);
            }

            return rig;
        }

        private static string ReadStr(BinaryReader br)
        {
            int len = br.ReadInt32();
            if (len <= 0) return "";
            return Encoding.UTF8.GetString(br.ReadBytes(len));
        }
    }
}
