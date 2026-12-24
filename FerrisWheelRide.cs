using System;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using UnityEngine;

namespace Moonforged.ChristmasDecorations
{
    // One authoritative, timestamped phase per ride. Clients reproduce its pose
    // locally rather than sending sixteen transform updates across the network.
    public sealed class FerrisWheelRide : MonoBehaviour
    {
        private const string StateKey = "MoonforgedFerrisWheelState";
        private const string SeatRpc = "MoonforgedFerrisWheelSeat";
        private const string ToggleRpc = "MoonforgedFerrisWheelToggle";
        private const string ClickRpc = "MoonforgedFerrisWheelClick";
        private const float BoardingTime = 8f;
        private const float RampTime = 2f;
        private const float SpeedMultiplier = 1.3225f;
        private const float IndexTime = 4f / SpeedMultiplier;
        private const float RiderExpiry = 4f;
        private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
        private static AudioClip music;
        private static float RideTime { get { return (music && music.length > 10f ? music.length : 180f) / SpeedMultiplier; } }
        private enum Phase
        {
            Idle, LoadWait, CloseLoad, IndexLoad, OpenLoad, CloseRide,
            Ride, ReturnHome, OpenUnload, UnloadWait, CloseUnload,
            IndexUnload, OpenIdle, ManualClose, ManualRide, ManualStopping, ManualOpen
        }
        private sealed class Rider
        {
            public int Cart;
            public float Until;
        }
        private readonly Dictionary<long, Rider> riders = new Dictionary<long, Rider>();
        private readonly List<long> expired = new List<long>();
        private readonly Transform[] carts = new Transform[8];
        private readonly Rigidbody[] cartBodies = new Rigidbody[8];
        private readonly BoxCollider[] cabinSensors = new BoxCollider[8];
        private float dockEmptySince = -1f;
        private readonly Vector3[] radial = new Vector3[8];
        private readonly Quaternion[] cartRest = new Quaternion[8];
        // A shared mesh layout encodes the address of every physical bulb in
        // UV0; each placed wheel has its own tiny animated color texture.
        private sealed class PixelLayout
        {
            public Mesh Mesh;
            public float[] Angle;
            public float[] Radius;
            public int Width;
        }
        private sealed class PixelPanel
        {
            public PixelLayout Layout;
            public Texture2D Texture;
            public Material Material;
            public Color32[] Pixels;
        }
        private static readonly Dictionary<Mesh, PixelLayout> LayoutCache = new Dictionary<Mesh, PixelLayout>();
        private readonly List<PixelPanel> pixelPanels = new List<PixelPanel>();
        private readonly List<Renderer>[] lights = { new List<Renderer>(), new List<Renderer>(), new List<Renderer>() };
        private const float EffectSeconds = 8f;
        private const int EffectCount = 7;
        private static readonly Color[] Palette = { new Color(1f, 0.06f, 0.025f), new Color(1f, 0.68f, 0.12f), new Color(0.06f, 0.85f, 0.22f) };
        private ZNetView view;
        private Transform rotor, ramp;
        private Rigidbody rotorBody, rampBody;
        private Quaternion rotorRest, rampRaised;
        private Vector3 rotorCenter, rampHinge;
        private MaterialPropertyBlock block;
        private AudioSource speaker, buttonAudio;
        private Transform buttonOff, buttonOn;
        private Renderer buttonOffRenderer;
        private bool buttonPending, predictedOn;
        private string pendingState;
        private float buttonPendingUntil;
        private float manualStartSpeed;
        private long manualMusicTicks;
        private readonly List<Renderer> stars = new List<Renderer>();
        private readonly List<Light> starLights = new List<Light>();
        private string lastState = "";
        private Phase phase;
        private long phaseTicks, audioTicks;
        private float startAngle;
        private int dock, unloaded;
        private int reportedCart = -1;
        private float nextReport, nextLight, nextAudioSync, ownerReadyAt;
        private bool registered, wasOwner, ready, physicsInitialized;

        public static void Install(GameObject prefab, AudioClip clip)
        {
            music = clip;
            Transform wheel = prefab.transform.Find("Ferris Wheel Rotation");
            Transform board = prefab.transform.Find("Plane");
            if (!wheel || !board)
            {
                Debug.LogWarning("Moonforged Ferris wheel: missing rotor or ramp.");
                return;
            }
            for (int i = 1; i <= 8; i++)
                if (!wheel.Find("Cart" + i))
                {
                    Debug.LogWarning("Moonforged Ferris wheel: missing Cart" + i);
                    return;
                }
            // Keep the Unity clips as previews only. No competing Animator
            // writes during the in-game network-controlled ride.
            foreach (Animator animator in prefab.GetComponentsInChildren<Animator>(true))
                animator.enabled = false;
            foreach (Animation animation in prefab.GetComponentsInChildren<Animation>(true))
            {
                animation.playAutomatically = false;
                animation.Stop();
                animation.enabled = false;
            }
            // Placement ghosts use the same prefab but are not actual networked
            // rides. Leave their authored transforms and colliders static.
            foreach (Rigidbody body in prefab.GetComponentsInChildren<Rigidbody>(true))
            {
                body.isKinematic = true;
                body.useGravity = false;
                body.interpolation = RigidbodyInterpolation.None;
            }
            FixFlatRampCollider(board);
            // Preserve each authored Chair and its attach transform. The FBX is
            // scaled by 100; Valheim applies detach offsets in attach-local units.
            foreach (Chair chair in wheel.GetComponentsInChildren<Chair>(true))
            {
                if (!chair.m_attachPoint) continue;
                float distance = chair.m_attachPoint.TransformVector(chair.m_detachOffset).magnitude;
                if (distance > 1.5f || distance < 0.05f)
                    chair.m_detachOffset = chair.m_attachPoint.InverseTransformVector(prefab.transform.up * 0.5f);
            }
            if (!clip) Debug.LogWarning("Moonforged Ferris wheel: Ferris_Wheel audio not in bundle.");
            if (!prefab.GetComponent<FerrisWheelRide>()) prefab.AddComponent<FerrisWheelRide>();
            Transform button = prefab.transform.Find("Button_off");
            if (button && !button.GetComponent<FerrisWheelButton>())
                button.gameObject.AddComponent<FerrisWheelButton>();
        }

        // A flat (coplanar) plane cannot be cooked as a convex MeshCollider.
        // Align a thin box to the real imported plane, not its world AABB.
        private static void FixFlatRampCollider(Transform board)
        {
            MeshCollider old = board.GetComponent<MeshCollider>();
            if (!old || !old.convex || board.GetComponent<BoxCollider>() ||
                board.Find("FerrisRampSolidCollider")) return;
            Mesh mesh = old.sharedMesh;
            if (!mesh || !mesh.isReadable)
            {
                Debug.LogWarning("Moonforged Ferris wheel: ramp mesh is not readable; add a thin BoxCollider in Unity.");
                return;
            }
            Vector3[] vertices = mesh.vertices;
            int[] triangles = mesh.triangles;
            if (vertices.Length < 3 || triangles.Length < 3) return;
            Vector3 normal = Vector3.zero;
            for (int i = 0; i + 2 < triangles.Length; i += 3)
            {
                Vector3 a = vertices[triangles[i]];
                Vector3 b = vertices[triangles[i + 1]];
                Vector3 c = vertices[triangles[i + 2]];
                normal = Vector3.Cross(b - a, c - a);
                if (normal.sqrMagnitude > 1e-14f) break;
            }
            if (normal.sqrMagnitude <= 1e-14f) return;
            normal.Normalize();
            // The top face has to point upward in the authored raised pose.
            if (Vector3.Dot(board.TransformDirection(normal), board.root.up) < 0f) normal = -normal;
            Vector3 right = Vector3.ProjectOnPlane(Vector3.right, normal).normalized;
            if (right.sqrMagnitude < 0.1f)
                right = Vector3.ProjectOnPlane(Vector3.forward, normal).normalized;
            Vector3 forward = Vector3.Cross(right, normal).normalized;
            Quaternion frame = Quaternion.LookRotation(forward, normal);
            Quaternion inverse = Quaternion.Inverse(frame);
            Bounds bounds = new Bounds(inverse * vertices[0], Vector3.zero);
            foreach (Vector3 vertex in vertices) bounds.Encapsulate(inverse * vertex);
            // Only replace the failed flat convex mesh, not a future solid ramp.
            if (bounds.size.y > 0.002f) return;
            float worldScale = board.TransformVector(normal).magnitude;
            float thickness = 0.10f / Mathf.Max(worldScale, 0.001f);
            Vector3 size = bounds.size;
            size.y = Mathf.Max(size.y, thickness);
            Vector3 center = bounds.center;
            center.y = bounds.max.y - size.y * 0.5f;
            GameObject solid = new GameObject("FerrisRampSolidCollider");
            solid.layer = board.gameObject.layer;
            solid.transform.SetParent(board, false);
            solid.transform.localPosition = frame * center;
            solid.transform.localRotation = frame;
            BoxCollider box = solid.AddComponent<BoxCollider>();
            box.size = size;
            box.sharedMaterial = old.sharedMaterial;
            old.enabled = false;
            old.sharedMesh = null;
            Debug.Log("Moonforged Ferris wheel: replaced flat ramp collider with a fitted solid box.");
        }

        private static Rigidbody PrepareBody(Transform part)
        {
            Rigidbody body = part.GetComponent<Rigidbody>();
            if (!body) body = part.gameObject.AddComponent<Rigidbody>();
            body.isKinematic = true;
            body.useGravity = false;
            body.interpolation = RigidbodyInterpolation.Interpolate;
            body.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;
            return body;
        }

        private void Awake()
        {
            view = GetComponent<ZNetView>();
        }

        private void InitializePlacedRide()
        {
            // ZNetView is intentionally invalid on Valheim placement ghosts.
            // Never reparent carts or add moving bodies on a preview.
            if (ready || !view || !view.IsValid()) return;
            rotor = transform.Find("Ferris Wheel Rotation");
            ramp = transform.Find("Plane");
            if (!rotor || !ramp) return;
            rotorRest = rotor.localRotation;
            rotorCenter = rotor.localPosition;
            rampHinge = ramp.localPosition;
            rampRaised = ramp.localRotation;
            rotorBody = PrepareBody(rotor);
            rampBody = PrepareBody(ramp);
            for (int i = 0; i < 8; i++)
            {
                carts[i] = rotor.Find("Cart" + (i + 1));
                if (!carts[i]) return;
                radial[i] = Vector3.Scale(carts[i].localPosition, rotor.localScale);
                cartRest[i] = Quaternion.Inverse(transform.rotation) * carts[i].rotation;
                cartBodies[i] = PrepareBody(carts[i]);
                if (!cartBodies[i]) return;
            }
            if (!rotorBody || !rampBody) return;
            // Each cart must have its own moving physics pose. Leaving it under
            // a rotating Rigidbody would rotate/interpolate its body twice.
            // Preserve authored seat/collider transforms and world orientation.
            for (int i = 0; i < 8; i++)
            {
                carts[i].SetParent(transform, true);
                cabinSensors[i] = MakeCabinSensor(carts[i]);
                InstallCabinLamp(carts[i], i + 1);
            }
            string[] names = { "Phase Red", "Phase Gold", "Phase Green" };
            for (int side = 1; side <= 2; side++)
            {
                Transform bulbPart = rotor.Find("Ferris Bulbs " + side);
                if (!bulbPart) continue;
                if (TryMakePixelPanel(bulbPart)) continue;
                // Older or incompatible bundles keep their original three
                // phase chase rather than losing all illumination.
                for (int i = 0; i < 3; i++)
                {
                    Transform child = bulbPart.Find(names[i]);
                    Renderer renderer = child ? child.GetComponent<Renderer>() : null;
                    if (!renderer) continue;
                    foreach (Material mat in renderer.sharedMaterials)
                        if (mat) mat.EnableKeyword("_EMISSION");
                    lights[i].Add(renderer);
                }
            }
            block = new MaterialPropertyBlock();
            buttonOff = transform.Find("Button_off");
            if (buttonOff)
            {
                buttonOffRenderer = buttonOff.GetComponent<Renderer>();
                buttonOn = buttonOff.Find("Button_on");
                if (buttonOn)
                    foreach (Collider col in buttonOn.GetComponentsInChildren<Collider>(true)) col.enabled = false;
            }
            InstallRainbowStars();
            ready = true;
        }

        // Create a world-unit effect anchor at the actual glass center.
        // The cart/FBX hierarchy has a scale of 100 or more.
        private static Transform EffectAnchor(Transform parent, string name, Vector3 center)
        {
            GameObject anchor = new GameObject(name);
            anchor.layer = parent.gameObject.layer;
            anchor.transform.SetParent(parent, false);
            anchor.transform.localPosition = parent.InverseTransformPoint(center);
            Vector3 scale = parent.lossyScale;
            anchor.transform.localScale = new Vector3(
                1f / Mathf.Max(Mathf.Abs(scale.x), 0.00001f),
                1f / Mathf.Max(Mathf.Abs(scale.y), 0.00001f),
                1f / Mathf.Max(Mathf.Abs(scale.z), 0.00001f));
            return anchor.transform;
        }
        private static void PlaceEffect(Transform effect, Transform anchor)
        {
            effect.SetParent(anchor, false);
            effect.localPosition = Vector3.zero;
            effect.localRotation = Quaternion.identity;
            effect.localScale = Vector3.one;
        }

        private void InstallCabinLamp(Transform cart, int index)
        {
            Transform lamp = cart.Find("Lamp" + index);
            if (!lamp || cart.Find("FerrisCabinLampEffects")) return;
            Vector3 center = lamp.position;
            bool found = false;
            foreach (Transform child in lamp)
            {
                if (!child.name.StartsWith("Lamp.", StringComparison.OrdinalIgnoreCase)) continue;
                MeshFilter glass = child.GetComponent<MeshFilter>();
                if (!glass || !glass.sharedMesh) continue;
                center = glass.transform.TransformPoint(glass.sharedMesh.bounds.center);
                found = true;
                break;
            }
            if (!found)
            {
                MeshFilter shell = lamp.GetComponent<MeshFilter>();
                if (shell && shell.sharedMesh) center = shell.transform.TransformPoint(shell.sharedMesh.bounds.center);
            }
            Light point = lamp.GetComponentInChildren<Light>(true);
            ParticleSystem flare = null;
            foreach (ParticleSystem candidate in lamp.GetComponentsInChildren<ParticleSystem>(true))
                if (string.Equals(candidate.name, "flare", StringComparison.OrdinalIgnoreCase))
                { flare = candidate; break; }
            Transform anchor = EffectAnchor(cart, "FerrisCabinLampEffects", center);
            if (!point)
            {
                GameObject go = new GameObject("Point Light");
                go.transform.SetParent(anchor, false);
                point = go.AddComponent<Light>();
            }
            PlaceEffect(point.transform, anchor);
            point.type = LightType.Point;
            point.color = new Color(1f, 0.78431374f, 0.28627452f, 1f);
            point.intensity = 2f;
            point.range = 3.5f;
            point.shadows = LightShadows.None;
            point.enabled = true;
            LightFlicker flicker = point.GetComponent<LightFlicker>();
            if (flicker) flicker.m_movement = 0f;
            LightLod lod = point.GetComponent<LightLod>();
            if (lod) lod.m_shadowLod = false;
            point.gameObject.SetActive(true);
            if (!flare && ZNetScene.instance != null)
            {
                GameObject torch = ZNetScene.instance.GetPrefab("piece_walltorch");
                if (torch)
                    foreach (ParticleSystem candidate in torch.GetComponentsInChildren<ParticleSystem>(true))
                        if (string.Equals(candidate.name, "flare", StringComparison.OrdinalIgnoreCase))
                        {
                            flare = Instantiate(candidate.gameObject, anchor, false).GetComponent<ParticleSystem>();
                            break;
                        }
            }
            if (!flare) return;
            PlaceEffect(flare.transform, anchor);
            flare.gameObject.SetActive(true);
            flare.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            var main = flare.main;
            main.simulationSpace = ParticleSystemSimulationSpace.Local;
            main.scalingMode = ParticleSystemScalingMode.Local;
            main.startSpeed = 0f;
            main.gravityModifier = 0f;
            main.startDelay = 0f;
            main.startLifetime = float.PositiveInfinity;
            main.startSize3D = false;
            main.startSize = 0.32f;
            main.startColor = new Color(1f, 0.6f, 0.25f, 0.55f);
            main.maxParticles = 1;
            main.loop = true;
            main.playOnAwake = true;
            var shape = flare.shape; shape.enabled = false;
            var velocity = flare.velocityOverLifetime; velocity.enabled = false;
            var force = flare.forceOverLifetime; force.enabled = false;
            var noise = flare.noise; noise.enabled = false;
            var emission = flare.emission;
            emission.enabled = true;
            emission.rateOverTime = 0f;
            emission.rateOverDistance = 0f;
            emission.SetBursts(new[] { new ParticleSystem.Burst(0f, (short)1) });
            flare.Play(true);
        }

        private void InstallRainbowStars()
        {
            foreach (string name in new[] { "Star", "Star.001" })
            {
                Transform part = rotor.Find(name);
                if (!part) continue;
                Renderer renderer = part.GetComponent<Renderer>();
                if (!renderer) renderer = part.GetComponentInChildren<Renderer>(true);
                if (!renderer) continue;
                foreach (Material mat in renderer.sharedMaterials)
                    if (mat && mat.HasProperty("_EmissionColor")) mat.EnableKeyword("_EMISSION");
                stars.Add(renderer);
                MeshFilter filter = renderer.GetComponent<MeshFilter>();
                Vector3 center = filter && filter.sharedMesh ?
                    filter.transform.TransformPoint(filter.sharedMesh.bounds.center) : part.position;
                Transform anchor = EffectAnchor(part, "FerrisRainbowStarGlow", center);
                Light light = anchor.gameObject.AddComponent<Light>();
                light.type = LightType.Point;
                light.intensity = 1.8f;
                light.range = 3f;
                light.shadows = LightShadows.None;
                starLights.Add(light);
            }
        }

        private static int PixelFind(int[] parent, int i)
        {
            while (parent[i] != i)
            {
                parent[i] = parent[parent[i]];
                i = parent[i];
            }
            return i;
        }
        private static void PixelUnion(int[] parent, int a, int b)
        {
            int ra = PixelFind(parent, a), rb = PixelFind(parent, b);
            if (ra != rb) parent[rb] = ra;
        }

        private PixelLayout BuildPixelLayout(Mesh source, Transform bulbPart)
        {
            PixelLayout cached;
            if (LayoutCache.TryGetValue(source, out cached)) return cached;
            if (!source.isReadable || source.vertexCount == 0) return null;
            Vector3[] vertices = source.vertices;
            int[] tris = source.triangles;
            int count = vertices.Length;
            int[] parent = new int[count];
            var weld = new Dictionary<Vector3Int, int>(count);
            for (int i = 0; i < count; i++) parent[i] = i;
            // FBX duplicates vertices at normal/UV seams. Weld positions only
            // for connectivity, leaving the original mesh geometry intact.
            // Matches the verified Unity editor bulb-splitting method.
            for (int i = 0; i < count; i++)
            {
                Vector3 v = vertices[i];
                Vector3Int key = new Vector3Int(Mathf.RoundToInt(v.x * 10000000f),
                    Mathf.RoundToInt(v.y * 10000000f), Mathf.RoundToInt(v.z * 10000000f));
                int old;
                if (weld.TryGetValue(key, out old)) PixelUnion(parent, old, i);
                else weld.Add(key, i);
            }
            for (int i = 0; i + 2 < tris.Length; i += 3)
            {
                PixelUnion(parent, tris[i], tris[i + 1]);
                PixelUnion(parent, tris[i], tris[i + 2]);
            }
            var ids = new Dictionary<int, int>();
            var centers = new List<Vector3>();
            var sizes = new List<int>();
            int[] bulbId = new int[count];
            for (int i = 0; i < count; i++)
            {
                int root = PixelFind(parent, i), id;
                if (!ids.TryGetValue(root, out id))
                {
                    id = centers.Count;
                    ids.Add(root, id);
                    centers.Add(Vector3.zero);
                    sizes.Add(0);
                }
                bulbId[i] = id;
                centers[id] += vertices[i];
                sizes[id]++;
            }
            int bulbs = centers.Count;
            int width = Mathf.NextPowerOfTwo(bulbs);
            if (bulbs < 100 || width > SystemInfo.maxTextureSize)
            {
                Debug.LogWarning("Moonforged Ferris lights: unexpected bulb count " + bulbs + " on " + bulbPart.name);
                return null;
            }
            float[] angle = new float[bulbs], radius = new float[bulbs];
            float maxRadius = 0f;
            for (int i = 0; i < bulbs; i++)
            {
                Vector3 center = rotor.InverseTransformPoint(bulbPart.TransformPoint(centers[i] / sizes[i]));
                angle[i] = Mathf.Repeat(Mathf.Atan2(center.x, center.z) / (Mathf.PI * 2f), 1f);
                radius[i] = Mathf.Sqrt(center.x * center.x + center.z * center.z);
                maxRadius = Mathf.Max(maxRadius, radius[i]);
            }
            if (maxRadius <= 0.00001f) return null;
            for (int i = 0; i < bulbs; i++) radius[i] /= maxRadius;
            Vector2[] uv = new Vector2[count];
            for (int i = 0; i < count; i++)
                uv[i] = new Vector2((bulbId[i] + 0.5f) / width, 0.5f);
            Mesh mesh = UnityEngine.Object.Instantiate(source);
            mesh.name = source.name + "_FerrisPixelLayout";
            mesh.uv = uv;
            PixelLayout layout = new PixelLayout { Mesh = mesh, Angle = angle, Radius = radius, Width = width };
            LayoutCache.Add(source, layout);
            Debug.Log("Moonforged Ferris lights: mapped " + bulbs + " individual bulbs on " + bulbPart.name);
            return layout;
        }

        private bool TryMakePixelPanel(Transform bulbPart)
        {
            MeshFilter filter = bulbPart.GetComponent<MeshFilter>();
            MeshRenderer renderer = bulbPart.GetComponent<MeshRenderer>();
            Transform red = bulbPart.Find("Phase Red");
            Renderer template = red ? red.GetComponent<Renderer>() : null;
            Material original = template ? template.sharedMaterial : renderer ? renderer.sharedMaterial : null;
            if (!filter || !filter.sharedMesh || !renderer || !original ||
                !original.HasProperty("_MainTex") || !original.HasProperty("_EmissionMap") ||
                !original.HasProperty("_Color") || !original.HasProperty("_EmissionColor")) return false;
            PixelLayout layout = BuildPixelLayout(filter.sharedMesh, bulbPart);
            if (layout == null) return false;
            Texture2D texture = new Texture2D(layout.Width, 1, TextureFormat.RGBA32, false, false);
            texture.name = bulbPart.name + "_RuntimeColors";
            texture.filterMode = FilterMode.Point;
            texture.wrapMode = TextureWrapMode.Clamp;
            Material material = new Material(original);
            material.name = bulbPart.name + "_PixelShow";
            material.SetColor("_Color", Color.white);
            material.SetColor("_EmissionColor", Color.white * Mathf.LinearToGammaSpace(1.6f));
            material.SetTexture("_MainTex", texture);
            material.SetTexture("_EmissionMap", texture);
            material.SetTextureScale("_MainTex", Vector2.one);
            material.SetTextureOffset("_MainTex", Vector2.zero);
            material.SetTextureScale("_EmissionMap", Vector2.one);
            material.SetTextureOffset("_EmissionMap", Vector2.zero);
            material.EnableKeyword("_EMISSION");
            PixelPanel panel = new PixelPanel { Layout = layout, Texture = texture,
                Material = material, Pixels = new Color32[layout.Width] };
            PaintPanel(panel, 0f, true);
            filter.sharedMesh = layout.Mesh;
            // All source triangles use the same addressing texture, including
            // any imported submeshes. No individual bulb renderers are needed.
            Material[] materials = new Material[layout.Mesh.subMeshCount];
            for (int i = 0; i < materials.Length; i++) materials[i] = material;
            renderer.sharedMaterials = materials;
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            foreach (string name in new[] { "Phase Red", "Phase Gold", "Phase Green" })
            {
                Transform phase = bulbPart.Find(name);
                Renderer old = phase ? phase.GetComponent<Renderer>() : null;
                if (old) old.enabled = false;
            }
            renderer.enabled = true;
            pixelPanels.Add(panel);
            return true;
        }

        private static Color Hue(float hue, float saturation = 0.9f)
        {
            return Color.HSVToRGB(Mathf.Repeat(hue, 1f), saturation, 1f);
        }
        private static float Pulse(float position, float width)
        {
            float distance = Mathf.Abs(Mathf.Repeat(position + 0.5f, 1f) - 0.5f);
            return 1f - Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(distance / width));
        }
        private static Color LightEffect(int mode, float t, float a, float r)
        {
            switch (mode)
            {
                case 0: // continuous rainbow chase around all sectors
                    return Hue(a - t * 0.10f, 0.84f) * (0.65f + 0.35f * r);
                case 1: // center-to-rim traveling radial shockwaves
                {
                    float wave = Pulse(r * 1.7f - t * 0.85f, 0.19f);
                    return Color.Lerp(new Color(0.035f, 0.07f, 0.06f),
                        Hue(0.30f + t * 0.035f, 0.68f), wave);
                }
                case 2: // spinning three-arm spiral
                {
                    float wave = Pulse(a * 3f + r * 1.35f - t * 0.55f, 0.15f);
                    return Color.Lerp(new Color(0.025f, 0.03f, 0.04f),
                        Hue(0.52f + t * 0.07f, 0.85f), wave);
                }
                case 3: // three breathing, rotating fan blades
                {
                    float width = 0.16f + 0.15f * (0.5f + 0.5f * Mathf.Sin(t * 1.5f));
                    float fan = Pulse(a * 3f - t * 0.35f, width);
                    float radiusGate = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((0.3f +
                        0.7f * (0.5f + 0.5f * Mathf.Sin(t * 1.4f)) - r) * 7f + 0.5f));
                    return Color.Lerp(new Color(0.035f, 0.02f, 0.04f),
                        Hue(0.75f + t * 0.055f, 0.62f), fan * radiusGate);
                }
                case 4: // alternating multicolor spokes / sector bands
                {
                    int spoke = Mathf.FloorToInt(Mathf.Repeat(a + t * 0.06f, 1f) * 24f);
                    Color color = Hue((spoke % 6) / 6f + t * 0.03f);
                    return color * ((spoke % 2 == 0) ? 1f : 0.38f);
                }
                case 5: // rim comets with a dim supporting spoke pattern
                {
                    float chase = Pulse(a * 3f - t * 0.8f, 0.22f);
                    float edge = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.75f, 0.96f, r));
                    Color background = new Color(0.055f, 0.035f, 0.08f);
                    return Color.Lerp(background, Hue(a + t * 0.04f, 0.75f),
                        chase * (0.13f + 0.87f * edge));
                }
                default: // whole-wheel smooth color fade, no harsh strobing
                    return Hue(t * 0.14f + 0.08f, 0.72f) * (0.75f + 0.25f *
                        (0.5f + 0.5f * Mathf.Sin(t * 1.7f)));
            }
        }

        private static long shuffledGroup = long.MinValue;
        private static readonly int[] shuffledEffects = new int[EffectCount];
        private static readonly int[] previousEffects = new int[EffectCount];

        private static void ShuffleEffects(long group, int[] order)
        {
            // Fixed integer PRNG: the same shared clock produces the same order on every client.
            uint random = unchecked((uint)group * 747796405u + 2891336453u);
            for (int i = 0; i < order.Length; i++) order[i] = i;
            for (int i = order.Length - 1; i > 0; i--)
            {
                random ^= random << 13; random ^= random >> 17; random ^= random << 5;
                int j = (int)(random % (uint)(i + 1));
                int swap = order[i]; order[i] = order[j]; order[j] = swap;
            }
        }

        private static void SelectEffects(long slot, out int mode, out int previous)
        {
            long group = slot / EffectCount;
            int index = (int)(slot % EffectCount);
            if (group != shuffledGroup)
            {
                ShuffleEffects(group - 1, previousEffects);
                ShuffleEffects(group, shuffledEffects);
                // Swap with a middle element only; the last entry remains stable
                // for the next group's boundary check.
                if (shuffledEffects[0] == previousEffects[EffectCount - 1])
                {
                    int swap = shuffledEffects[0];
                    shuffledEffects[0] = shuffledEffects[1];
                    shuffledEffects[1] = swap;
                }
                shuffledGroup = group;
            }
            mode = shuffledEffects[index];
            previous = index == 0 ? previousEffects[EffectCount - 1] : shuffledEffects[index - 1];
        }

        private static void PaintPanel(PixelPanel panel, float t, bool standby, int mode = 0, int previous = 0)
        {
            float blend = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t / 0.8f));
            for (int i = 0; i < panel.Layout.Angle.Length; i++)
            {
                float a = panel.Layout.Angle[i], r = panel.Layout.Radius[i];
                Color color;
                if (standby)
                {
                    // The Christmas three-color chase remains visible while
                    // idle, with no expensive extra renderer or light per bulb.
                    int band = Mathf.FloorToInt(a * 24f + r * 9f + t);
                    color = Palette[((band % Palette.Length) + Palette.Length) % Palette.Length];
                }
                else
                {
                    color = LightEffect(mode, t, a, r);
                    if (blend < 1f) color = Color.Lerp(LightEffect(previous, EffectSeconds + t, a, r), color, blend);
                }
                panel.Pixels[i] = (Color32)color;
            }
            panel.Texture.SetPixels32(panel.Pixels);
            panel.Texture.Apply(false, false);
        }

        private long Now { get { return ZNet.instance.GetTime().Ticks; } }
        private float Elapsed(long now)
        {
            return Mathf.Max(0f, (float)((now - phaseTicks) / (double)TimeSpan.TicksPerSecond));
        }
        private int CartOf(Transform point)
        {
            if (!point) return -1;
            for (int i = 0; i < carts.Length; i++)
                if (carts[i] && (point == carts[i] || point.IsChildOf(carts[i]))) return i;
            return -1;
        }
        private static BoxCollider MakeCabinSensor(Transform cart)
        {
            // The cart's mesh is expressed along local X/Y horizontally and Z
            // vertically. Cover the passenger interior, not the suspension or
            // boarding platform. It automatically follows any author scaling.
            MeshFilter filter = cart.GetComponent<MeshFilter>();
            if (!filter || !filter.sharedMesh) return null;
            Bounds bounds = filter.sharedMesh.bounds;
            Vector3 size = bounds.size;
            if (size.x <= 0f || size.y <= 0f || size.z <= 0f) return null;
            GameObject sensor = new GameObject("Ferris_Cabin_Passenger_Sensor");
            sensor.layer = 2; // Ignore Raycast; never block walking or interaction.
            sensor.transform.SetParent(cart, false);
            BoxCollider box = sensor.AddComponent<BoxCollider>();
            box.isTrigger = true;
            box.center = new Vector3(bounds.center.x, bounds.center.y, bounds.min.z + size.z * 0.37f);
            box.size = new Vector3(size.x * 0.82f, size.y * 0.82f, size.z * 0.68f);
            return box;
        }

        private int LocalCart()
        {
            Player player = Player.m_localPlayer;
            if (!player || player.IsDead()) return -1;
            int seated = CartOf(player.GetAttachPoint());
            if (seated >= 0) return seated;
            // Continuous membership check rather than counting trigger enters
            // and exits: jumping, dismounting, disconnecting or teleporting
            // cannot leave behind a phantom passenger. Each client reports
            // its own player, so the owner counts multiple people separately.
            Vector3 body = player.transform.position + transform.up * 0.5f;
            for (int i = 0; i < cabinSensors.Length; i++)
            {
                BoxCollider sensor = cabinSensors[i];
                if (!sensor) continue;
                Vector3 p = sensor.transform.InverseTransformPoint(body) - sensor.center;
                Vector3 half = sensor.size * 0.5f;
                if (Mathf.Abs(p.x) <= half.x && Mathf.Abs(p.y) <= half.y && Mathf.Abs(p.z) <= half.z)
                    return i;
            }
            return -1;
        }

        public bool CanBoard(Chair chair)
        {
            if (!ready || !view || !view.IsValid()) return false;
            ReadState();
            int cart = CartOf(chair.m_attachPoint);
            // A passenger already inside this cabin can change seats or sit again mid-ride.
            if (cart >= 0 && LocalCart() == cart) return true;
            return cart >= 0 && cart == dock && (phase == Phase.Idle || phase == Phase.LoadWait);
        }

        private void Update()
        {
            if (!view || !view.IsValid() || ZNet.instance == null) return;
            if (!ready) InitializePlacedRide();
            if (!ready) return;
            if (!registered)
            {
                view.Register<int>(SeatRpc, ReceiveSeat);
                view.Register(ToggleRpc, ReceiveToggle);
                view.Register(ClickRpc, ReceiveClick);
                registered = true;
            }
            ReadState();
            long now = Now;
            bool owner = view.IsOwner();
            if (owner && !wasOwner)
            {
                // Rebuild occupancy from fresh heartbeats on ownership transfer.
                riders.Clear();
                ownerReadyAt = Time.unscaledTime + 2.5f;
            }
            wasOwner = owner;
            int local = LocalCart();
            if (local != reportedCart || local >= 0 && Time.unscaledTime >= nextReport)
            {
                if (owner) ReceiveSeat(0L, local);
                else view.InvokeRPC(SeatRpc, local);
                reportedCart = local;
                nextReport = Time.unscaledTime + 0.65f;
            }
            if (owner)
            {
                SweepRiders();
                if (Time.unscaledTime >= ownerReadyAt) Advance(now, local);
            }
            if (buttonPending && (lastState != pendingState || Time.unscaledTime >= buttonPendingUntil))
                buttonPending = false;
            PaintButton(buttonPending ? predictedOn : ButtonOn);
            UpdateAudio(now);
            if (Time.unscaledTime >= nextLight)
            {
                nextLight = Time.unscaledTime + 0.05f;
                // Use the synchronized world clock; convert to float only
                // after the modulo so the animation stays smooth.
                long effectTicks = (long)(EffectSeconds * TimeSpan.TicksPerSecond);
                long slot = now / effectTicks;
                float effectTime = (float)((now % effectTicks) / (double)TimeSpan.TicksPerSecond);
                float standbyCycle = (float)((now / (double)TimeSpan.TicksPerSecond) % 3.0);
                int mode, previous;
                SelectEffects(slot, out mode, out previous);
                foreach (PixelPanel panel in pixelPanels)
                    PaintPanel(panel, phase == Phase.Idle ? standbyCycle : effectTime, phase == Phase.Idle, mode, previous);
                Color starColor = Color.HSVToRGB((float)((now / (double)TimeSpan.TicksPerSecond % 10.0) / 10.0), 1f, 1f);
                foreach (Renderer star in stars)
                {
                    if (!star) continue;
                    star.GetPropertyBlock(block);
                    block.SetColor("_EmissionColor", starColor * 1.5f);
                    star.SetPropertyBlock(block);
                }
                foreach (Light light in starLights)
                    if (light) light.color = starColor;
                int step = (int)((now / (double)TimeSpan.TicksPerSecond) % 3.0);
                for (int i = 0; i < lights.Length; i++)
                    foreach (Renderer renderer in lights[i])
                    {
                        if (!renderer) continue;
                        renderer.GetPropertyBlock(block);
                        Color color = Palette[(i + step) % 3];
                        block.SetColor("_Color", color);
                        block.SetColor("_EmissionColor", color * Mathf.LinearToGammaSpace(1.6f));
                        renderer.SetPropertyBlock(block);
                    }
            }
        }

        private bool ButtonOn
        {
            get { return phase != Phase.Idle && phase != Phase.OpenIdle &&
                         phase != Phase.ManualStopping && phase != Phase.ManualOpen; }
        }
        private bool MayToggle
        {
            get { return phase == Phase.Idle || phase == Phase.ManualClose || phase == Phase.ManualRide; }
        }
        public string ButtonHover
        {
            get
            {
                if (!ready) return "Christmas Ferris Wheel";
                ReadState();
                if (phase == Phase.ManualStopping || phase == Phase.ManualOpen)
                    return "Christmas Ferris Wheel\nReturning to boarding platform";
                if (!MayToggle) return "Christmas Ferris Wheel\nRide in progress";
                return "Christmas Ferris Wheel\n[<color=yellow><b>E</b></color>] " +
                    ((buttonPending ? predictedOn : ButtonOn) ? "Stop ride (when empty)" : "Start ride (when empty)");
            }
        }
        public bool ToggleRide()
        {
            if (!ready || !view || !view.IsValid() || ZNet.instance == null || buttonPending) return false;
            ReadState();
            if (!MayToggle || LocalCart() >= 0) return false;
            if (view.IsOwner()) return TryToggle();
            pendingState = lastState;
            predictedOn = !ButtonOn;
            buttonPending = true;
            buttonPendingUntil = Time.unscaledTime + 0.75f;
            PaintButton(predictedOn);
            view.InvokeRPC(ToggleRpc);
            return true;
        }
        private void ReceiveToggle(long sender) { TryToggle(); }
        private bool TryToggle()
        {
            if (!view || !view.IsOwner()) return false;
            ReadState();
            SweepRiders();
            if (!MayToggle || Occupied(-1, LocalCart())) return false;
            long now = Now;
            if (phase == Phase.Idle)
                Set(Phase.ManualClose, now, startAngle, dock, 0);
            else if (phase == Phase.ManualClose)
            {
                float lowered = Smooth(Elapsed(now) / RampTime);
                Set(Phase.ManualOpen, now, startAngle, dock, 0, lowered);
            }
            else BeginManualStop(now);
            PaintButton(ButtonOn);
            view.InvokeRPC(ZNetView.Everybody, ClickRpc);
            return true;
        }
        private void PaintButton(bool on)
        {
            if (buttonOffRenderer) buttonOffRenderer.enabled = !on;
            if (buttonOn && buttonOn.gameObject.activeSelf != on) buttonOn.gameObject.SetActive(on);
        }
        private void ReceiveClick(long sender)
        {
            if (!buttonOff || ZNetScene.instance == null) return;
            GameObject lever = ZNetScene.instance.GetPrefab("vfx_lever");
            if (!lever)
            {
                GameObject obliterator = ZNetScene.instance.GetPrefab("incinerator");
                Incinerator incinerator = obliterator ? obliterator.GetComponent<Incinerator>() : null;
                if (incinerator != null)
                    foreach (var effect in incinerator.m_leverEffects.m_effectPrefabs)
                        if (effect.m_prefab && effect.m_prefab.name == "vfx_lever")
                        { lever = effect.m_prefab; break; }
            }
            ZSFX click = null;
            if (lever)
                foreach (ZSFX candidate in lever.GetComponentsInChildren<ZSFX>(true))
                    if (candidate.name == "sfx_lever") { click = candidate; break; }
            if (!click)
            {
                GameObject fallback = ZNetScene.instance.GetPrefab("sfx_gui_button");
                if (fallback) click = fallback.GetComponentInChildren<ZSFX>(true);
            }
            if (!click || click.m_audioClips == null || click.m_audioClips.Length == 0 || !click.m_audioClips[0]) return;
            if (!buttonAudio)
            {
                buttonAudio = buttonOff.gameObject.AddComponent<AudioSource>();
                buttonAudio.playOnAwake = false;
                buttonAudio.loop = false;
                buttonAudio.spatialBlend = 1f;
                buttonAudio.minDistance = 2f;
                buttonAudio.maxDistance = 15f;
                AudioSource source = click.GetComponent<AudioSource>();
                if (source) buttonAudio.outputAudioMixerGroup = source.outputAudioMixerGroup;
            }
            buttonAudio.PlayOneShot(click.m_audioClips[0], 0.7f);
        }

        private void ReceiveSeat(long sender, int cart)
        {
            if (!view || !view.IsOwner()) return;
            if (cart < 0 || cart >= 8) { riders.Remove(sender); return; }
            riders[sender] = new Rider { Cart = cart, Until = Time.unscaledTime + RiderExpiry };
        }
        private void SweepRiders()
        {
            expired.Clear();
            foreach (var pair in riders)
                if (pair.Value.Until < Time.unscaledTime) expired.Add(pair.Key);
            foreach (long id in expired) riders.Remove(id);
        }
        private bool Occupied(int cart, int local)
        {
            if (local >= 0 && (cart < 0 || local == cart)) return true;
            foreach (Rider rider in riders.Values)
                if (cart < 0 || rider.Cart == cart) return true;
            return false;
        }

        private void Advance(long now, int local)
        {
            float t = Elapsed(now);
            switch (phase)
            {
                case Phase.Idle:
                    if (Occupied(dock, local)) Set(Phase.LoadWait, now, startAngle, dock, dock);
                    break;
                case Phase.LoadWait:
                    if (t < BoardingTime) break;
                    // During loading and the scenic turn, unloaded stores the originating cabin.
                    // Leave the ramp raised while indexing between boarding cabins.
                    if (!Occupied(-1, local))
                        Set(Phase.Idle, now, startAngle, dock, 0);
                    else if (Occupied(dock, local) && BoardingSteps() < 7)
                        Set(Phase.IndexLoad, now, startAngle, dock, unloaded);
                    else
                        Set(Phase.CloseRide, now, startAngle, dock, unloaded);
                    break;
                case Phase.CloseLoad: // compatibility with an old saved phase
                    if (t >= RampTime) Set(Phase.OpenLoad, now, startAngle, dock, unloaded);
                    break;
                case Phase.IndexLoad:
                    if (t >= IndexTime) Set(Phase.LoadWait, now, startAngle + 45f, (dock + 1) % 8, unloaded);
                    break;
                case Phase.OpenLoad:
                    if (t >= RampTime) Set(Phase.LoadWait, now, startAngle, dock, unloaded);
                    break;
                case Phase.CloseRide:
                    if (t >= RampTime)
                    {
                        if (unloaded == -1 || !Occupied(-1, local))
                            Set(Phase.OpenIdle, now, startAngle, dock, 0);
                        else Set(Phase.Ride, now, startAngle, dock, unloaded);
                    }
                    break;
                case Phase.Ride:
                    // Complete one turn relative to the cabin that started boarding.
                    if (t >= RideTime) Set(Phase.OpenUnload, now, unloaded * 45f, unloaded, 0);
                    break;
                case Phase.ReturnHome: // compatibility with an old saved phase
                    if (t >= HomeTime()) Set(Phase.OpenUnload, now, 0f, 0, 0);
                    break;
                case Phase.OpenUnload:
                    if (t >= RampTime) RouteUnload(now, startAngle, dock, local);
                    break;
                case Phase.UnloadWait:
                    // The sensor counts standing and seated riders. Hold the
                    // ramp while anyone remains; after the last person exits
                    // this cabin, allow a brief clearance grace, then advance
                    // directly to the next occupied cabin (or the next empty cabin).
                    if (Occupied(dock, local))
                    {
                        dockEmptySince = -1f;
                        break;
                    }
                    if (dockEmptySince < 0f) dockEmptySince = Time.unscaledTime;
                    if (Time.unscaledTime - dockEmptySince < 1.25f) break;
                    if (!Occupied(-1, local))
                        Set(Phase.IndexUnload, now, startAngle, dock, (dock + 1) % 8);
                    else
                        RouteUnload(now, startAngle, dock, local);
                    break;
                case Phase.CloseUnload: // compatibility with an old saved phase
                    if (t >= RampTime) Set(Phase.OpenUnload, now, startAngle, dock, 0);
                    break;
                case Phase.IndexUnload:
                    if (t >= UnloadTravelTime())
                        RouteUnload(now, startAngle + 45f * UnloadSteps(), unloaded, local);
                    break;
                case Phase.OpenIdle:
                    if (t >= RampTime) Set(Phase.Idle, now, startAngle, dock, 0);
                    break;
                case Phase.ManualClose:
                    if (t >= RampTime)
                    {
                        if (Occupied(-1, local)) Set(Phase.OpenUnload, now, startAngle, dock, 0);
                        else Set(Phase.ManualRide, now, startAngle, dock, 0, 0f, now);
                    }
                    break;
                case Phase.ManualRide:
                    // Body sensors can catch a player who walked onto a cart
                    // without sitting; bring them home safely before unloading.
                    if (Occupied(-1, local)) BeginManualStop(now);
                    break;
                case Phase.ManualStopping:
                    if (t >= ManualStopDuration()) Set(Phase.OpenUnload, now, dock * 45f, dock, 0);
                    break;
                case Phase.ManualOpen:
                    if (t >= RampTime * Mathf.Clamp01(manualStartSpeed))
                        Set(Phase.Idle, now, startAngle, dock, 0);
                    break;
            }
        }
        private void RouteUnload(long now, float angle, int current, int local)
        {
            // The ramp is fully raised throughout unloading. Skip unoccupied
            // cabins while passengers remain; leave the last empty cabin docked.
            if (Occupied(current, local))
            {
                Set(Phase.UnloadWait, now, angle, current, 0);
                return;
            }
            for (int steps = 1; steps < 8; steps++)
            {
                int next = (current + steps) % 8;
                if (!Occupied(next, local)) continue;
                Set(Phase.IndexUnload, now, angle, current, next);
                return;
            }
            Set(Phase.Idle, now, angle, current, 0);
        }
        private int UnloadSteps() { return Mathf.Max(1, (unloaded - dock + 8) % 8); }
        private float UnloadTravelTime() { return IndexTime * UnloadSteps(); }
        private float HomeTime() { return IndexTime * (8 - dock); }
        private int BoardingSteps() { return (dock - unloaded + 8) % 8; }
        private float RideDegrees() { return 360f - 45f * BoardingSteps(); }

        private static float ManualAccelTime { get { return Mathf.Min(8f / SpeedMultiplier, RideTime * 0.25f); } }
        private static float ManualSpeed { get { return 360f / Mathf.Max(1f, RideTime - ManualAccelTime); } }
        private void ManualPose(float t, out float angle, out float speed)
        {
            float rampTime = ManualAccelTime;
            speed = ManualSpeed * Mathf.Clamp01(t / rampTime);
            angle = startAngle + (t < rampTime ? ManualSpeed * t * t / (2f * rampTime) :
                ManualSpeed * (t - rampTime * 0.5f));
        }
        private void BeginManualStop(long now)
        {
            float angle, speed;
            ManualPose(Elapsed(now), out angle, out speed);
            if (angle - startAngle < 0.05f && speed < 0.1f)
            {
                Set(Phase.ManualOpen, now, startAngle, dock, 0, 1f);
                return;
            }
            float brakingDistance = speed * speed / (2f * (ManualSpeed / ManualAccelTime));
            int target = Mathf.CeilToInt((angle + brakingDistance + 0.01f) / 45f) % 8;
            Set(Phase.ManualStopping, now, angle, target, 0, speed, manualMusicTicks);
        }
        private void StopPlan(out float initial, out float peak, out float accelerate, out float cruise, out float brake)
        {
            float distance = Mathf.Repeat(dock * 45f - startAngle, 360f);
            if (distance < 0.0001f) distance = 360f;
            initial = Mathf.Clamp(manualStartSpeed, 0f, ManualSpeed);
            float a = ManualSpeed / ManualAccelTime;
            if (initial > 0.001f && distance <= initial * initial / (2f * a))
            {
                peak = initial; accelerate = 0f; cruise = 0f;
                brake = 2f * distance / initial;
                return;
            }
            peak = Mathf.Min(ManualSpeed, Mathf.Sqrt(a * distance + initial * initial * 0.5f));
            accelerate = Mathf.Max(0f, (peak - initial) / a);
            brake = peak / a;
            float accelDistance = (initial + peak) * accelerate * 0.5f;
            float brakeDistance = peak * brake * 0.5f;
            cruise = Mathf.Max(0f, (distance - accelDistance - brakeDistance) / Mathf.Max(peak, 0.001f));
        }
        private float ManualStopDuration()
        {
            float initial, peak, accelerate, cruise, brake;
            StopPlan(out initial, out peak, out accelerate, out cruise, out brake);
            return accelerate + cruise + brake;
        }
        private float ManualStopDistance(float t)
        {
            float initial, peak, accelerate, cruise, brake;
            StopPlan(out initial, out peak, out accelerate, out cruise, out brake);
            t = Mathf.Clamp(t, 0f, accelerate + cruise + brake);
            if (accelerate > 0f && t < accelerate)
                return initial * t + (peak - initial) * t * t / (2f * accelerate);
            float distance = (initial + peak) * accelerate * 0.5f;
            t -= accelerate;
            if (t < cruise) return distance + peak * t;
            distance += peak * cruise;
            t = Mathf.Clamp(t - cruise, 0f, brake);
            return distance + (brake > 0f ? peak * (t - t * t / (2f * brake)) : 0f);
        }

        private void Set(Phase next, long now, float angle, int cart, int count, float speed = 0f, long track = 0)
        {
            if (!view.IsOwner()) return;
            view.GetZDO().Set(StateKey, string.Format(Culture, "{0}|{1}|{2:R}|{3}|{4}|{5:R}|{6}",
                (int)next, now, Mathf.Repeat(angle, 360f), cart, count, speed, track));
            ReadState();
        }
        private void ReadState()
        {
            string value = view.GetZDO().GetString(StateKey, "");
            if (value == lastState) return;
            string[] fields = value.Split('|');
            int mode, cart, count;
            long time;
            float angle;
            if ((fields.Length == 5 || fields.Length == 7) && int.TryParse(fields[0], out mode) &&
                mode >= 0 && mode <= (int)Phase.ManualOpen &&
                long.TryParse(fields[1], out time) &&
                float.TryParse(fields[2], NumberStyles.Float, Culture, out angle) &&
                !float.IsNaN(angle) && !float.IsInfinity(angle) &&
                int.TryParse(fields[3], out cart) && cart >= 0 && cart < 8 &&
                int.TryParse(fields[4], out count) && count >= -1 && count <= 8)
            {
                phase = (Phase)mode; phaseTicks = time; startAngle = angle; dock = cart; unloaded = count;
                float speed;
                long track;
                manualStartSpeed = fields.Length == 7 && float.TryParse(fields[5], NumberStyles.Float, Culture, out speed) &&
                    !float.IsNaN(speed) && !float.IsInfinity(speed) ? speed : 0f;
                manualMusicTicks = fields.Length == 7 && long.TryParse(fields[6], out track) ? track : 0;
                dockEmptySince = -1f;
            }
            lastState = value;
        }

        private static float Smooth(float t) { return Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t)); }
        private float RideFraction(float t)
        {
            float duration = RideTime;
            float easing = Mathf.Min(8f / SpeedMultiplier, duration * 0.25f);
            t = Mathf.Clamp(t, 0f, duration);
            float speed = 1f / (duration - easing);
            if (t < easing) return speed * t * t / (2f * easing);
            if (t < duration - easing) return speed * (t - easing * 0.5f);
            float left = duration - t;
            return 1f - speed * left * left / (2f * easing);
        }
        private void Evaluate(float t, out float angle, out float lowered)
        {
            angle = startAngle;
            lowered = 1f;
            switch (phase)
            {
                case Phase.Idle:
                case Phase.LoadWait:
                case Phase.UnloadWait: lowered = 0f; break;
                case Phase.CloseLoad:
                case Phase.CloseRide:
                case Phase.CloseUnload: lowered = Smooth(t / RampTime); break;
                case Phase.OpenLoad:
                case Phase.OpenUnload:
                case Phase.OpenIdle: lowered = 1f - Smooth(t / RampTime); break;
                case Phase.IndexLoad: lowered = 0f; angle += 45f * Smooth(t / IndexTime); break;
                case Phase.IndexUnload: lowered = 0f; angle += 45f * UnloadSteps() * Smooth(t / UnloadTravelTime()); break;
                case Phase.Ride: angle += RideDegrees() * RideFraction(t); break;
                case Phase.ReturnHome: angle += 45f * (8 - dock) * Smooth(t / HomeTime()); break;
                case Phase.ManualClose: lowered = Smooth(t / RampTime); break;
                case Phase.ManualRide:
                    float speed;
                    ManualPose(t, out angle, out speed);
                    break;
                case Phase.ManualStopping: angle += ManualStopDistance(t); break;
                case Phase.ManualOpen:
                    float fraction = Mathf.Clamp01(manualStartSpeed);
                    lowered = fraction * (1f - Smooth(t / Mathf.Max(0.01f, RampTime * fraction)));
                    break;
            }
        }
        private void FixedUpdate()
        {
            if (!ready || !view || !view.IsValid() || ZNet.instance == null) return;
            ReadState();
            float angle, lowered;
            Evaluate(Elapsed(Now), out angle, out lowered);
            Quaternion spin = rotorRest * Quaternion.AngleAxis(Mathf.Repeat(angle, 360f), Vector3.up);
            Quaternion wheelRotation = transform.rotation * spin;
            Quaternion rampRotation = transform.rotation * rampRaised * Quaternion.AngleAxis(-21f * lowered, Vector3.right);
            MoveBody(rotorBody, transform.TransformPoint(rotorCenter), wheelRotation);
            MoveBody(rampBody, transform.TransformPoint(rampHinge), rampRotation);
            for (int i = 0; i < 8; i++)
            {
                Vector3 target = transform.TransformPoint(rotorCenter + spin * radial[i]);
                MoveBody(cartBodies[i], target, transform.rotation * cartRest[i]);
            }
            physicsInitialized = true;
        }
        private void MoveBody(Rigidbody body, Vector3 target, Quaternion rotation)
        {
            // Catch up on initial load/large network corrections without
            // giving players a huge artificial physics impulse.
            if (!physicsInitialized || (body.position - target).sqrMagnitude > 1f ||
                Quaternion.Angle(body.rotation, rotation) > 15f)
            {
                body.position = target;
                body.rotation = rotation;
            }
            else
            {
                body.MovePosition(target);
                body.MoveRotation(rotation);
            }
        }

        private void UpdateAudio(long now)
        {
            bool manual = phase == Phase.ManualRide || phase == Phase.ManualStopping;
            if ((phase != Phase.Ride && !manual) || !music || music.samples <= 0 || music.frequency <= 0)
            {
                if (speaker && speaker.isPlaying) speaker.Stop();
                audioTicks = 0;
                return;
            }
            float phaseTime = Elapsed(now);
            long start = manual ? manualMusicTicks : phaseTicks;
            float t = manual ? Mathf.Max(0f, (float)((now - start) / (double)TimeSpan.TicksPerSecond)) : phaseTime;
            if ((!manual && (t >= RideTime || t >= music.length)) ||
                (phase == Phase.ManualStopping && phaseTime >= 2f))
            {
                if (speaker && speaker.isPlaying) speaker.Stop();
                return;
            }
            if (!speaker)
            {
                speaker = gameObject.AddComponent<AudioSource>();
                speaker.playOnAwake = false;
                speaker.loop = false;
                speaker.clip = music;
                speaker.spatialBlend = 1f;
                speaker.dopplerLevel = 0f;
                speaker.minDistance = 5f;
                speaker.maxDistance = 35f;
            }
            speaker.loop = manual;
            speaker.volume = 0.5f * (manual
                ? Mathf.Min(1f, t / 2f, phase == Phase.ManualStopping ? Mathf.Clamp01(1f - phaseTime / 2f) : 1f)
                : Mathf.Min(1f, t / 2f, (Mathf.Min(RideTime, music.length) - t) / 2f));
            float clipTime = manual ? Mathf.Repeat(t, music.length) : t;
            int sample = Mathf.Clamp((int)(clipTime * music.frequency), 0, music.samples - 1);
            if (!speaker.isPlaying || audioTicks != start)
            {
                speaker.Stop();
                speaker.timeSamples = sample;
                speaker.Play();
                audioTicks = start;
                nextAudioSync = Time.unscaledTime + 2f;
            }
            else if (Time.unscaledTime >= nextAudioSync)
            {
                nextAudioSync = Time.unscaledTime + 2f;
                if (Math.Abs(speaker.timeSamples - sample) > music.frequency * 0.45f)
                    speaker.timeSamples = sample;
            }
        }
        private void OnDestroy()
        {
            foreach (PixelPanel panel in pixelPanels)
            {
                if (panel.Texture) Destroy(panel.Texture);
                if (panel.Material) Destroy(panel.Material);
            }
            pixelPanels.Clear();
        }
        private void OnDisable()
        {
            if (speaker) speaker.Stop();
            audioTicks = 0;
            physicsInitialized = false;
            wasOwner = false;
            reportedCart = -1;
        }
    }

    public sealed class FerrisWheelButton : MonoBehaviour, Hoverable, Interactable
    {
        private FerrisWheelRide Ride { get { return GetComponentInParent<FerrisWheelRide>(); } }
        public string GetHoverName() { return "Christmas Ferris Wheel"; }
        public string GetHoverText() { return Ride ? Ride.ButtonHover : GetHoverName(); }
        public float GetHoverOffset() { return 0f; }
        public bool Interact(Humanoid user, bool hold, bool alt) { return !hold && Ride && Ride.ToggleRide(); }
        public bool UseItem(Humanoid user, ItemDrop.ItemData item) { return false; }
    }

    // Only the cabin actually at the open boarding platform may be mounted.
    // Normal Valheim Chair behavior elsewhere is left unchanged.
    [HarmonyPatch(typeof(Chair), nameof(Chair.Interact))]
    internal static class FerrisChairInteractPatch
    {
        private static bool Prefix(Chair __instance, ref bool __result)
        {
            FerrisWheelRide ride = __instance.GetComponentInParent<FerrisWheelRide>();
            if (!ride || ride.CanBoard(__instance)) return true;
            __result = false;
            return false;
        }
    }

    [HarmonyPatch(typeof(Chair), nameof(Chair.GetHoverText))]
    internal static class FerrisChairHoverPatch
    {
        private static void Postfix(Chair __instance, ref string __result)
        {
            FerrisWheelRide ride = __instance.GetComponentInParent<FerrisWheelRide>();
            if (ride && !ride.CanBoard(__instance))
                __result = "Christmas Ferris Wheel\nWait until this cabin is ready for boarding.";
        }
    }
}
