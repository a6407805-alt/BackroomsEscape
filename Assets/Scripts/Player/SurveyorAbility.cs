using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.InputSystem;

namespace Backrooms
{
    /// <summary>
    /// Playable loadout for The Surveyor (Risk of Rain 2 EVA Astronaut):
    /// - First-person Rotary Survey Gun viewmodel (real Blender DUEL mesh from surveyor_model.bin.gz)
    /// - M1: Spool &amp; fire rotary rounds that knock back &amp; stagger SCPs (while making loud noise!)
    /// - M2 / [G]: Acoustic LiDAR Scan Pulse that pings nearby SCPs, Exit Doors, and Drum Pieces through fog
    /// </summary>
    public class SurveyorAbility : MonoBehaviour
    {
        public static bool IsSurveyorSelected
        {
            get => PlayerPrefs.GetInt("char_surveyor", 0) == 1;
            set { PlayerPrefs.SetInt("char_surveyor", value ? 1 : 0); PlayerPrefs.Save(); }
        }

        public static string ModelPath => Path.Combine(Application.streamingAssetsPath, "Entities", "surveyor", "surveyor_model.bin.gz");

        public float Spool01 { get; private set; }
        public bool IsFiring { get; private set; }
        public float PulseCooldown01 => Mathf.Clamp01(_pulseCooldown / PulseCooldownSeconds);

        private const float PulseCooldownSeconds = 10f;

        private PlayerController _player;
        private Transform _vmRoot;
        private Transform _barrelsPivot;
        private Vector3 _barrelAxis = Vector3.forward;
        private float _fireAccum;
        private float _pulseCooldown;
        private float _muzzleKick;
        private AudioSource _sfx;
        private Light _muzzleFlash;

        private static AudioClip _shotClip, _pingClip;

        private class ScanEcho
        {
            public GameObject go;
            public float life;
        }
        private readonly List<ScanEcho> _echoes = new List<ScanEcho>();
        private GameObject _pulseRing;
        private float _pulseRingAge = -1f;

        public void Init(PlayerController player)
        {
            _player = player;
            _sfx = gameObject.AddComponent<AudioSource>();
            _sfx.spatialBlend = 0f;
            _sfx.volume = 0.55f;
            RefreshActive();
        }

        public void RefreshActive()
        {
            bool active = IsSurveyorSelected;
            if (!active)
            {
                if (_vmRoot != null) _vmRoot.gameObject.SetActive(false);
                Spool01 = 0f;
                IsFiring = false;
                return;
            }
            EnsureViewmodel();
            if (_vmRoot != null) _vmRoot.gameObject.SetActive(true);
        }

        private void EnsureViewmodel()
        {
            if (_vmRoot != null || _player == null || _player.Cam == null) return;
            var model = DuelModelLoader.Load(ModelPath);
            if (model == null) return;

            _vmRoot = new GameObject("SurveyorMinigunVM").transform;
            _vmRoot.SetParent(_player.Cam.transform, false);
            _vmRoot.localPosition = new Vector3(0.26f, -0.26f, 0.34f);
            _vmRoot.localRotation = Quaternion.Euler(2f, -6f, 0f);
            _vmRoot.localScale = Vector3.one * 0.72f;

            Vector3 handPivot = model.Bones.TryGetValue("hand.R", out var hb) ? hb.head : Vector3.zero;

            foreach (var (partName, mesh, matIndices) in model.Parts)
            {
                if (partName != "hand.R" && partName != "hand.R@barrels") continue;
                var go = new GameObject(partName);
                go.transform.SetParent(_vmRoot, false);

                if (model.Bones.TryGetValue(partName, out var b))
                {
                    go.transform.localPosition = b.head - handPivot;
                    if (partName == "hand.R@barrels")
                    {
                        Vector3 axis = b.tail - b.head;
                        if (axis.sqrMagnitude > 1e-6f) _barrelAxis = axis.normalized;
                        _barrelsPivot = go.transform;
                    }
                }

                var mf = go.AddComponent<MeshFilter>();
                mf.sharedMesh = mesh;
                var mr = go.AddComponent<MeshRenderer>();
                var mats = new Material[matIndices.Length];
                for (int i = 0; i < matIndices.Length; i++)
                    mats[i] = model.Materials[Mathf.Clamp(matIndices[i], 0, model.Materials.Count - 1)];
                mr.sharedMaterials = mats;
                mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            }

            var flGo = new GameObject("MuzzleFlash");
            flGo.transform.SetParent(_vmRoot, false);
            flGo.transform.localPosition = new Vector3(0f, 0.05f, 0.92f);
            _muzzleFlash = flGo.AddComponent<Light>();
            _muzzleFlash.type = LightType.Point;
            _muzzleFlash.color = new Color(1f, 0.72f, 0.25f);
            _muzzleFlash.range = 7f;
            _muzzleFlash.intensity = 0f;
            _muzzleFlash.enabled = false;
        }

        private void Update()
        {
            float dt = Time.deltaTime;
            UpdateEchoes(dt);

            if (!IsSurveyorSelected || _player == null || _player.Dead || _player.Downed)
            {
                if (_vmRoot != null && _vmRoot.gameObject.activeSelf) _vmRoot.gameObject.SetActive(false);
                Spool01 = 0f;
                IsFiring = false;
                return;
            }

            EnsureViewmodel();
            if (_vmRoot != null && !_vmRoot.gameObject.activeSelf) _vmRoot.gameObject.SetActive(true);

            _pulseCooldown = Mathf.Max(0f, _pulseCooldown - dt);
            _muzzleKick = Mathf.MoveTowards(_muzzleKick, 0f, dt * 0.25f);

            var mouse = Mouse.current;
            var kb = Keyboard.current;
            bool ctl = _player.ControlsEnabled && GameBoot.Instance != null && GameBoot.Instance.State == GameBoot.Mode.Playing;

            bool holdFire = ctl && mouse != null && mouse.leftButton.isPressed && Cursor.lockState == CursorLockMode.Locked;
            if (holdFire) Spool01 = Mathf.MoveTowards(Spool01, 1f, dt / 0.85f);
            else Spool01 = Mathf.MoveTowards(Spool01, 0f, dt * 1.4f);

            IsFiring = holdFire && Spool01 > 0.35f;

            if (_barrelsPivot != null && Spool01 > 0.01f)
                _barrelsPivot.Rotate(_barrelAxis, Spool01 * 1250f * dt, Space.Self);

            if (_vmRoot != null)
            {
                float sway = IsFiring ? Mathf.Sin(Time.time * 48f) * 0.004f : 0f;
                _vmRoot.localPosition = new Vector3(0.26f + sway, -0.26f + sway * 0.5f, 0.34f - _muzzleKick);
            }

            if (_muzzleFlash != null)
            {
                _muzzleFlash.enabled = _muzzleKick > 0.01f;
                _muzzleFlash.intensity = _muzzleKick * 90f;
            }

            if (IsFiring)
            {
                float rate = Mathf.Lerp(4f, 11f, Spool01);
                _fireAccum += dt * rate;
                if (_fireAccum >= 1f)
                {
                    _fireAccum -= 1f;
                    FireMinigunRound();
                }
            }
            else
            {
                _fireAccum = 0.5f;
            }

            bool wantPulse = ctl && ((mouse != null && mouse.rightButton.wasPressedThisFrame) || (kb != null && kb.gKey.wasPressedThisFrame));
            if (wantPulse && _pulseCooldown <= 0f)
            {
                TriggerLidarPulse();
            }
        }

        private void FireMinigunRound()
        {
            _muzzleKick = 0.032f;
            _player.Shake(0.08f);
            _sfx.pitch = Random.Range(0.92f, 1.12f);
            _sfx.PlayOneShot(GetShotClip(), 0.42f);
            NoiseSystem.Emit(_player.transform.position, 28f);

            var cam = _player.Cam;
            if (cam == null) return;
            Vector3 spread = cam.transform.right * Random.Range(-0.022f, 0.022f) + cam.transform.up * Random.Range(-0.022f, 0.022f);
            Vector3 dir = (cam.transform.forward + spread).normalized;
            Vector3 start = cam.transform.position + cam.transform.right * 0.22f - cam.transform.up * 0.14f + cam.transform.forward * 0.6f;

            Vector3 end = start + dir * 48f;
            if (Physics.Raycast(cam.transform.position, dir, out var hit, 48f, ~0, QueryTriggerInteraction.Ignore))
                end = hit.point;

            SpawnTracer(start, end);

            // Check SCP hit along shot ray (bounding-sphere check so non-collider SCPs also get knocked back!)
            if (EntityDirector.Instance != null)
            {
                EntityAgent best = null;
                float bestDist = Vector3.Distance(cam.transform.position, end) + 0.5f;
                foreach (var a in EntityDirector.Instance.Alive)
                {
                    if (a == null) continue;
                    Vector3 chest = a.transform.position + Vector3.up * (a.Def.height * 0.55f);
                    Vector3 to = chest - cam.transform.position;
                    float proj = Vector3.Dot(to, dir);
                    if (proj <= 0.5f || proj > bestDist) continue;
                    float perp = Vector3.Cross(to, dir).magnitude;
                    if (perp < 0.85f)
                    {
                        best = a;
                        bestDist = proj;
                    }
                }
                if (best != null)
                {
                    best.PushBack(dir, 0.75f, 0.35f);
                }
            }
        }

        private void TriggerLidarPulse()
        {
            _pulseCooldown = PulseCooldownSeconds;
            _sfx.pitch = 1f;
            _sfx.PlayOneShot(GetPingClip(), 0.7f);
            NoiseSystem.Emit(_player.transform.position, 22f);

            // Expanding translucent cyan LiDAR sphere
            if (_pulseRing != null) Destroy(_pulseRing);
            _pulseRing = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            _pulseRing.name = "LidarPulse";
            Destroy(_pulseRing.GetComponent<Collider>());
            _pulseRing.transform.position = _player.transform.position + Vector3.up * 1.2f;
            _pulseRing.transform.localScale = Vector3.one;
            var r = _pulseRing.GetComponent<Renderer>();
            r.sharedMaterial = Mats.Emissive(new Color(0.15f, 0.82f, 1.0f), 1.6f);
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            _pulseRingAge = 0f;

            Vector3 origin = _player.transform.position;
            const float range = 55f;

            // Tag SCPs (red) + knock close ones slightly
            if (EntityDirector.Instance != null)
            {
                foreach (var a in EntityDirector.Instance.Alive)
                {
                    if (a == null) continue;
                    float d = Vector3.Distance(origin, a.transform.position);
                    if (d <= range)
                    {
                        SpawnEcho(a.transform.position + Vector3.up * (a.Def.height * 0.6f), new Color(1f, 0.18f, 0.15f), 0.45f, 5.5f);
                        if (d < 12f) a.PushBack(a.transform.position - origin, 4.5f, 1.8f);
                    }
                }
            }

            // Tag Exit Doors (green)
            foreach (var door in FindObjectsByType<ExitDoor>(FindObjectsSortMode.None))
            {
                if (Vector3.Distance(origin, door.transform.position) <= range)
                    SpawnEcho(door.transform.position + Vector3.up * 1.4f, new Color(0.2f, 1f, 0.4f), 0.55f, 6f);
            }

            // Tag Aaron's Drum Pieces (cyan)
            if (GameBoot.Instance != null)
            {
                foreach (var kv in GameBoot.Instance.PieceSpots)
                {
                    if (GameBoot.Instance.Placed.Contains(kv.Key) || GameBoot.Instance.Carried.Contains(kv.Key)) continue;
                    if (Vector3.Distance(origin, kv.Value) <= range)
                        SpawnEcho(kv.Value + Vector3.up * 0.7f, new Color(0.2f, 0.85f, 1f), 0.4f, 6f);
                }
            }

            GameUI.Instance?.Toast("LIDAR PULSE: ENTITIES, EXITS & PIECES TAGGED", 3f);
        }

        private void SpawnEcho(Vector3 pos, Color color, float size, float duration)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = "LidarEcho";
            Destroy(go.GetComponent<Collider>());
            go.transform.position = pos;
            go.transform.localScale = Vector3.one * size;
            go.transform.rotation = Quaternion.Euler(45f, 45f, 0f);
            var r = go.GetComponent<Renderer>();
            r.sharedMaterial = Mats.Emissive(color, 3.2f);
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            _echoes.Add(new ScanEcho { go = go, life = duration });
        }

        private static void SpawnTracer(Vector3 a, Vector3 b)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = "Tracer";
            Destroy(go.GetComponent<Collider>());
            Vector3 d = b - a;
            float len = Mathf.Max(0.2f, d.magnitude);
            go.transform.position = (a + b) * 0.5f;
            go.transform.rotation = Quaternion.LookRotation(d / len);
            go.transform.localScale = new Vector3(0.025f, 0.025f, len);
            var r = go.GetComponent<Renderer>();
            r.sharedMaterial = Mats.Emissive(new Color(1f, 0.72f, 0.2f), 4f);
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            Destroy(go, 0.055f);
        }

        private void UpdateEchoes(float dt)
        {
            if (_pulseRing != null && _pulseRingAge >= 0f)
            {
                _pulseRingAge += dt;
                float u = _pulseRingAge / 0.65f;
                if (u >= 1f) { Destroy(_pulseRing); _pulseRing = null; _pulseRingAge = -1f; }
                else _pulseRing.transform.localScale = Vector3.one * Mathf.Lerp(1f, 38f, u);
            }

            for (int i = _echoes.Count - 1; i >= 0; i--)
            {
                var e = _echoes[i];
                e.life -= dt;
                if (e.go == null || e.life <= 0f)
                {
                    if (e.go != null) Destroy(e.go);
                    _echoes.RemoveAt(i);
                    continue;
                }
                e.go.transform.Rotate(0f, 95f * dt, 0f, Space.World);
                float s = Mathf.Lerp(0.05f, 0.45f, Mathf.Clamp01(e.life));
                e.go.transform.localScale = Vector3.one * s;
            }
        }

        private static AudioClip GetShotClip()
        {
            if (_shotClip != null) return _shotClip;
            const int rate = 22050;
            int n = Mathf.RoundToInt(rate * 0.09f);
            var d = new float[n];
            var rng = new System.Random(42);
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)rate;
                float env = Mathf.Exp(-t * 42f);
                float pop = Mathf.Sin(2f * Mathf.PI * (180f - t * 900f) * t);
                float grit = (float)rng.NextDouble() * 2f - 1f;
                d[i] = Mathf.Clamp((pop * 0.6f + grit * 0.55f) * env, -0.95f, 0.95f);
            }
            _shotClip = AudioClip.Create("SurveyorShot", n, 1, rate, false);
            _shotClip.SetData(d, 0);
            return _shotClip;
        }

        private static AudioClip GetPingClip()
        {
            if (_pingClip != null) return _pingClip;
            const int rate = 22050;
            int n = Mathf.RoundToInt(rate * 0.55f);
            var d = new float[n];
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)rate;
                float env = Mathf.Exp(-t * 5.2f);
                float sweep = Mathf.Sin(2f * Mathf.PI * (620f + 540f * Mathf.Exp(-t * 8f)) * t);
                d[i] = Mathf.Clamp(sweep * env * 0.55f, -0.95f, 0.95f);
            }
            _pingClip = AudioClip.Create("SurveyorLidarPing", n, 1, rate, false);
            _pingClip.SetData(d, 0);
            return _pingClip;
        }
    }
}
