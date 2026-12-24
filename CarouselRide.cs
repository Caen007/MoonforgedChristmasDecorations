using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace Moonforged.ChristmasDecorations
{
    // One network-authoritative ride timeline; clients reconstruct the same angle.
    public sealed class CarouselRide : MonoBehaviour
    {
        private const string StateKey = "MoonforgedCarouselRide";
        private const string SeatRpc = "MoonforgedCarouselSeat";
        private const string ToggleRpc = "MoonforgedCarouselToggle";
        private const string ButtonClickRpc = "MoonforgedCarouselButtonClick";
        private const float Distance = 3600f;
        private static float Duration { get { return music != null && music.length > 1f ? music.length : 230f; } }
        private static float Ramp { get { return Mathf.Min(8f, Duration / 4f); } }
        private static float Speed { get { return Distance / (Duration - Ramp); } }
        private const float Brake = 4f;
        private const float EmptyGrace = 1.25f;
        private const float AudioSyncInterval = 2f;
        private const float AudioDriftTolerance = 0.45f;
        private const float GarlandGlow = 2.0f;
        private const float PathGlow = 1.25f;
        private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
        private static AudioClip music;
        private readonly Dictionary<long, float> riders = new Dictionary<long, float>();
        private readonly List<long> expired = new List<long>();
        private ZNetView view;
        private Transform pivot;
        private Rigidbody movingBody;
        private bool physicsPoseInitialized;
        private Quaternion initialRotation;
        private Transform offButton, onButton;
        private Renderer offRenderer;
        private Collider onCollider;
        private AudioSource audioSource;
        private AudioSource buttonAudio;
        private bool buttonIsOn;
        private bool pendingButton;
        private bool pendingButtonOn;
        private float pendingUntil;
        private string pendingState;
        private float nextReport, nextLight, nextSweep, nextAudioSync;
        private float emptySince = -1f;
        private bool wasSeated, registered;
        private long audioTimeline;
        private string lastState = "";
        private int mode; // 0 stopped, 1 full ride, 2 braking
        private long startTicks, musicStartTicks;
        private float startAngle, startSpeed;
        private readonly List<Renderer> garlands = new List<Renderer>();
        private readonly List<Renderer> paths = new List<Renderer>();
        private MaterialPropertyBlock block;
        private static readonly Color[] GarlandPalette = { Color.red, Color.yellow, Color.blue };
        private static readonly Color[] PathPalette = { Color.white, Color.yellow };

        public static void Install(GameObject prefab, AudioClip clip)
        {
            music = clip;
            Transform moving = prefab.transform.Find("Moving_Part");
            Transform button = prefab.transform.Find("Button_off");
            if (!moving || !button)
            {
                Debug.LogWarning("Moonforged carousel: missing moving part or button.");
                return;
            }

            // Preserve all Chair components and seat transforms authored in Unity.
            // The floor collider is a child of Moving_Part. Give the rotating
            // assembly a kinematic body so Valheim can read its ground velocity.
            Rigidbody body = moving.GetComponent<Rigidbody>() ?? moving.gameObject.AddComponent<Rigidbody>();
            body.isKinematic = true;
            body.useGravity = false;
            body.interpolation = RigidbodyInterpolation.Interpolate;

            // Prevent the imported legacy animation from overriding the controller.
            foreach (Animation animationComponent in prefab.GetComponentsInChildren<Animation>(true))
            {
                animationComponent.playAutomatically = false;
                animationComponent.Stop();
                animationComponent.enabled = false;
            }

            foreach (string name in new[] { "Garland Lights", "Garland Lights 2" })
            {
                Transform part = prefab.transform.Find(name);
                if (part != null) PrepareGarland(part);
            }
            InstallLanternLights(prefab);
            if (!prefab.GetComponent<CarouselRide>()) prefab.AddComponent<CarouselRide>();
            if (!button.GetComponent<CarouselButton>()) button.gameObject.AddComponent<CarouselButton>();
        }

        private static void InstallLanternLights(GameObject prefab)
        {
            Transform root = prefab.transform;
            if (root.Find("Carousel_Lantern_Effects")) return;

            var lamps = new List<Transform>();
            Light lightTemplate = null;
            ParticleSystem flareTemplate = null;
            for (int i = 1; i <= 8; i++)
            {
                Transform lamp = root.Find("Lamp" + i);
                if (!lamp) continue;
                lamps.Add(lamp);
                if (!lightTemplate)
                    lightTemplate = lamp.GetComponentInChildren<Light>(true);
                if (!flareTemplate)
                    foreach (ParticleSystem candidate in lamp.GetComponentsInChildren<ParticleSystem>(true))
                        if (string.Equals(candidate.name, "flare", StringComparison.OrdinalIgnoreCase))
                        {
                            flareTemplate = candidate;
                            break;
                        }
            }
            if (lamps.Count == 0) return;

            // If the author removes the test flare in Unity, fall back to the
            // vanilla torch flare, rather than requiring another bundle edit.
            GameObject torch = ZNetScene.instance != null ? ZNetScene.instance.GetPrefab("piece_walltorch") : null;
            if (torch)
            {
                if (!lightTemplate) lightTemplate = torch.GetComponentInChildren<Light>(true);
                if (!flareTemplate)
                    foreach (ParticleSystem candidate in torch.GetComponentsInChildren<ParticleSystem>(true))
                        if (string.Equals(candidate.name, "flare", StringComparison.OrdinalIgnoreCase))
                        {
                            flareTemplate = candidate;
                            break;
                        }
            }

            // Lamp imports have scale 100 and their pivots are at the carousel
            // center. The effect anchors are instead children of the unit-scale
            // carousel root, at the actual lantern glass centers.
            GameObject effects = new GameObject("Carousel_Lantern_Effects");
            effects.SetActive(false);
            effects.transform.SetParent(root, false);
            effects.layer = root.gameObject.layer;
            foreach (Transform lamp in lamps)
            {
                Vector3 center;
                if (!TryGetLanternCenter(lamp, out center))
                {
                    Debug.LogWarning("Moonforged carousel: missing lantern geometry " + lamp.name);
                    continue;
                }
                GameObject anchor = new GameObject(lamp.name + "_LightAnchor");
                anchor.transform.SetParent(effects.transform, false);
                anchor.transform.localPosition = root.InverseTransformPoint(center);
                anchor.layer = root.gameObject.layer;

                GameObject point = lightTemplate
                    ? UnityEngine.Object.Instantiate(lightTemplate.gameObject, anchor.transform, false)
                    : new GameObject("Point Light");
                point.name = "Point Light";
                point.transform.SetParent(anchor.transform, false);
                point.transform.localPosition = Vector3.zero;
                point.transform.localRotation = Quaternion.identity;
                point.transform.localScale = Vector3.one;
                point.layer = root.gameObject.layer;
                Light light = point.GetComponent<Light>() ?? point.AddComponent<Light>();
                light.enabled = true;
                light.type = LightType.Point;
                light.color = new Color(1f, 0.78431374f, 0.28627452f, 1f);
                light.intensity = 2f;
                light.range = 3.5f;
                // Eight overlapping shadow-casting lights are expensive.
                light.shadows = LightShadows.None;
                LightFlicker flicker = point.GetComponent<LightFlicker>();
                if (flicker) flicker.m_movement = 0f;
                LightLod lod = point.GetComponent<LightLod>();
                if (lod) lod.m_shadowLod = false;
                point.SetActive(true);

                if (flareTemplate)
                {
                    GameObject flareObject = UnityEngine.Object.Instantiate(flareTemplate.gameObject, anchor.transform, false);
                    flareObject.name = "flare";
                    flareObject.transform.localPosition = Vector3.zero;
                    flareObject.transform.localRotation = Quaternion.identity;
                    flareObject.transform.localScale = Vector3.one;
                    flareObject.layer = root.gameObject.layer;
                    ParticleSystem flare = flareObject.GetComponent<ParticleSystem>();
                    flare.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                    var main = flare.main;
                    main.simulationSpace = ParticleSystemSimulationSpace.Local;
                    main.scalingMode = ParticleSystemScalingMode.Local;
                    main.startSpeed = 0f;
                    main.gravityModifier = 0f;
                    main.startDelay = 0f;
                    main.startLifetime = float.PositiveInfinity;
                    main.startSize = 0.32f;
                    main.startColor = new Color(1f, 0.6f, 0.25f, 0.55f);
                    main.maxParticles = 1;
                    main.loop = true;
                    main.playOnAwake = true;
                    var shape = flare.shape;
                    shape.enabled = false;
                    var velocity = flare.velocityOverLifetime;
                    velocity.enabled = false;
                    var force = flare.forceOverLifetime;
                    force.enabled = false;
                    var noise = flare.noise;
                    noise.enabled = false;
                    var emission = flare.emission;
                    emission.enabled = true;
                    emission.rateOverTime = 0f;
                    emission.rateOverDistance = 0f;
                    emission.SetBursts(new[] { new ParticleSystem.Burst(0f, (short)1) });
                    flareObject.SetActive(true);
                }
            }

            // Disable the authored test emitters only after cloning all eight.
            // Their lantern meshes and any other authored components are retained.
            foreach (Transform lamp in lamps)
            {
                foreach (Light old in lamp.GetComponentsInChildren<Light>(true))
                {
                    old.enabled = false;
                    LightFlicker oldFlicker = old.GetComponent<LightFlicker>();
                    if (oldFlicker) oldFlicker.enabled = false;
                    LightLod oldLod = old.GetComponent<LightLod>();
                    if (oldLod) oldLod.enabled = false;
                }
                foreach (ParticleSystem old in lamp.GetComponentsInChildren<ParticleSystem>(true))
                    if (string.Equals(old.name, "flare", StringComparison.OrdinalIgnoreCase))
                        old.gameObject.SetActive(false);
            }
            effects.SetActive(true);
        }

        private static bool TryGetLanternCenter(Transform lamp, out Vector3 center)
        {
            // Four lanterns have a separate glass mesh; use its actual bounds.
            foreach (Transform child in lamp)
            {
                if (!child.name.StartsWith("Lamp.", StringComparison.OrdinalIgnoreCase)) continue;
                BoxCollider glass = child.GetComponent<BoxCollider>();
                if (glass)
                {
                    center = child.TransformPoint(glass.center);
                    return true;
                }
                MeshFilter filter = child.GetComponent<MeshFilter>();
                if (filter && filter.sharedMesh)
                {
                    center = child.TransformPoint(filter.sharedMesh.bounds.center);
                    return true;
                }
            }
            // The other four lanterns have only their whole-lamp collider.
            BoxCollider shell = lamp.GetComponent<BoxCollider>();
            if (shell)
            {
                center = lamp.TransformPoint(shell.center) - Vector3.up * 0.035f;
                return true;
            }
            MeshFilter mesh = lamp.GetComponent<MeshFilter>();
            if (mesh && mesh.sharedMesh)
            {
                center = lamp.TransformPoint(mesh.sharedMesh.bounds.center);
                return true;
            }
            center = Vector3.zero;
            return false;
        }

        // FBX bulbs were merged into single meshes. Split triangle indices into
        // three color groups by welded connected component, retaining vertices,
        // normals, UVs and the original physical geometry.
        private static void PrepareGarland(Transform part)
        {
            MeshFilter filter = part.GetComponent<MeshFilter>();
            Renderer renderer = part.GetComponent<Renderer>();
            if (!filter || !renderer || !filter.sharedMesh || !filter.sharedMesh.isReadable) return;
            Mesh source = filter.sharedMesh;
            if (source.subMeshCount != 1 || renderer.sharedMaterials.Length != 1) return;
            Vector3[] vertices = source.vertices;
            int[] triangles = source.triangles;
            if (vertices.Length == 0 || triangles.Length == 0) return;
            int[] parents = new int[vertices.Length];
            var weld = new Dictionary<Vector3Int, int>();
            for (int i = 0; i < vertices.Length; i++)
            {
                parents[i] = i;
                Vector3 p = vertices[i] * 10000000f;
                Vector3Int key = new Vector3Int(Mathf.RoundToInt(p.x), Mathf.RoundToInt(p.y), Mathf.RoundToInt(p.z));
                int other;
                if (weld.TryGetValue(key, out other)) Union(parents, i, other);
                else weld.Add(key, i);
            }
            for (int i = 0; i < triangles.Length; i += 3)
            {
                Union(parents, triangles[i], triangles[i + 1]);
                Union(parents, triangles[i], triangles[i + 2]);
            }
            var sums = new Dictionary<int, Vector3>();
            var counts = new Dictionary<int, int>();
            for (int i = 0; i < vertices.Length; i++)
            {
                int root = Find(parents, i);
                Vector3 sum;
                int count;
                sums.TryGetValue(root, out sum);
                counts.TryGetValue(root, out count);
                sums[root] = sum + vertices[i];
                counts[root] = count + 1;
            }
            var components = new List<int>(sums.Keys);
            if (components.Count < 3)
            {
                Debug.LogWarning("Moonforged carousel: garland bulbs could not be separated: " + part.name);
                return;
            }
            components.Sort((a, b) =>
            {
                Vector3 aa = part.localRotation * (sums[a] / counts[a]);
                Vector3 bb = part.localRotation * (sums[b] / counts[b]);
                int result = Mathf.Atan2(aa.z, aa.x).CompareTo(Mathf.Atan2(bb.z, bb.x));
                return result == 0 ? a.CompareTo(b) : result;
            });
            var groups = new Dictionary<int, int>();
            for (int i = 0; i < components.Count; i++) groups[components[i]] = i % 3;
            var indices = new[] { new List<int>(), new List<int>(), new List<int>() };
            for (int i = 0; i < triangles.Length; i += 3)
            {
                List<int> group = indices[groups[Find(parents, triangles[i])]];
                group.Add(triangles[i]); group.Add(triangles[i + 1]); group.Add(triangles[i + 2]);
            }
            Mesh mesh = UnityEngine.Object.Instantiate(source);
            mesh.name = source.name + "_CarouselChase";
            mesh.subMeshCount = 3;
            for (int i = 0; i < 3; i++) mesh.SetTriangles(indices[i], i, false);
            mesh.bounds = source.bounds;
            Material material = renderer.sharedMaterial;
            filter.sharedMesh = mesh;
            renderer.sharedMaterials = new[] { material, material, material };
        }

        private static int Find(int[] parent, int i)
        {
            while (parent[i] != i) { parent[i] = parent[parent[i]]; i = parent[i]; }
            return i;
        }
        private static void Union(int[] parent, int a, int b)
        {
            int aa = Find(parent, a), bb = Find(parent, b);
            if (aa != bb) parent[aa] = bb;
        }

        private void Awake()
        {
            view = GetComponent<ZNetView>();
            pivot = transform.Find("Moving_Part");
            if (pivot)
            {
                initialRotation = pivot.localRotation;
                movingBody = pivot.GetComponent<Rigidbody>();
            }
            offButton = transform.Find("Button_off");
            if (offButton)
            {
                offRenderer = offButton.GetComponent<Renderer>();
                onButton = offButton.Find("Button_on");
                if (onButton) onCollider = onButton.GetComponent<Collider>();
            }
            foreach (string name in new[] { "Garland Lights", "Garland Lights 2" })
                AddLight(name, garlands);
            for (int i = 1; i <= 3; i++) AddLight("Christmas Bulb Path " + i + " - Mesh", paths);
            block = new MaterialPropertyBlock();
        }

        private void AddLight(string name, List<Renderer> list)
        {
            Transform child = transform.Find(name);
            if (!child) return;
            Renderer renderer = child.GetComponent<Renderer>();
            if (!renderer) return;
            foreach (Material material in renderer.sharedMaterials)
                if (material) material.EnableKeyword("_EMISSION");
            list.Add(renderer);
        }

        private void Update()
        {
            if (!pivot || !view || !view.IsValid() || ZNet.instance == null) return;
            if (!registered)
            {
                view.Register<bool, bool>(SeatRpc, ReceiveSeat);
                view.Register(ToggleRpc, ReceiveToggle);
                view.Register(ButtonClickRpc, ReceiveButtonClick);
                registered = true;
            }
            long now = ZNet.instance.GetTime().Ticks;
            ReadState();
            float t = Mathf.Max(0f, (float)((now - startTicks) / (double)TimeSpan.TicksPerSecond));
            float angle, velocity;
            Evaluate(t, out angle, out velocity);

            bool running = mode == 1 && t < Duration || mode == 2 && t < Brake;
            if (view.IsOwner() && mode != 0 && !running) WriteState(0, now, angle, 0f);
            Player local = Player.m_localPlayer;
            Transform attach = local ? local.GetAttachPoint() : null;
            bool seated = attach && attach.IsChildOf(pivot);
            if (seated != wasSeated || seated && Time.time >= nextReport)
            {
                view.InvokeRPC(SeatRpc, seated, seated && !wasSeated);
                nextReport = Time.time + 0.75f;
                wasSeated = seated;
            }
            if (view.IsOwner())
            {
                if (Time.time >= nextSweep)
                {
                    nextSweep = Time.time + 0.75f;
                    if (RemoveExpiredRiders() && riders.Count == 0) QueueEmptyBrake();
                }
                // A short grace period lets another rider's heartbeat arrive,
                // including when ownership changes during the ride.
                if (emptySince >= 0f && riders.Count == 0 && !seated &&
                    Time.time - emptySince >= EmptyGrace)
                {
                    emptySince = -1f;
                    BeginBrake(now);
                }
            }
            else
            {
                emptySince = -1f;
            }
            // The switch reflects the commanded ride state, not the four-second
            // braking animation. Remote presses get immediate local feedback.
            if (pendingButton && (lastState != pendingState || Time.unscaledTime >= pendingUntil))
                pendingButton = false;
            SetButtonVisual(pendingButton ? pendingButtonOn : mode == 1 && t < Duration);
            UpdateAudio(running, now, velocity);
            if (Time.time >= nextLight)
            {
                nextLight = Time.time + 0.1f;
                double clock = now / (double)TimeSpan.TicksPerSecond;
                Paint(garlands, GarlandPalette, (int)(clock % 3.0), true, GarlandGlow);
                Paint(paths, PathPalette, (int)((clock / 0.8) % 2.0), false, PathGlow);
            }
        }

        private void FixedUpdate()
        {
            if (!pivot || !movingBody || !view || !view.IsValid() || ZNet.instance == null) return;
            ReadState();
            long now = ZNet.instance.GetTime().Ticks;
            float elapsed = Mathf.Max(0f, (float)((now - startTicks) / (double)TimeSpan.TicksPerSecond));
            float angle, velocity;
            Evaluate(elapsed, out angle, out velocity);
            Quaternion localRotation = Quaternion.AngleAxis(-Mathf.Repeat(angle, 360f), Vector3.up) * initialRotation;
            Quaternion worldRotation = pivot.parent ? pivot.parent.rotation * localRotation : localRotation;

            // Initial network catch-up must not generate a huge angular velocity.
            if (!physicsPoseInitialized || Quaternion.Angle(movingBody.rotation, worldRotation) > 10f)
            {
                movingBody.rotation = worldRotation;
                physicsPoseInitialized = true;
            }
            else
            {
                movingBody.MoveRotation(worldRotation);
            }
        }

        private void Paint(List<Renderer> list, Color[] palette, int step, bool chase, float glow)
        {
            foreach (Renderer renderer in list)
            {
                if (!renderer) continue;
                int count = renderer.sharedMaterials.Length;
                for (int i = 0; i < count; i++)
                {
                    renderer.GetPropertyBlock(block, i);
                    Color color = palette[(step + (chase ? i : 0)) % palette.Length];
                    block.SetColor("_EmissionColor", color * Mathf.LinearToGammaSpace(glow));
                    renderer.SetPropertyBlock(block, i);
                }
            }
        }

        private void UpdateAudio(bool running, long now, float velocity)
        {
            // The original ride timestamp survives braking. Every client,
            // including late arrivals, seeks to the same point in the song.
            double elapsed = (now - musicStartTicks) / (double)TimeSpan.TicksPerSecond;
            bool playing = running && music && musicStartTicks > 0 &&
                elapsed >= 0.0 && elapsed < music.length && music.samples > 0 && music.frequency > 0;
            if (!playing)
            {
                if (audioSource && audioSource.isPlaying) audioSource.Stop();
                audioTimeline = 0;
                return;
            }

            if (!audioSource)
            {
                audioSource = gameObject.AddComponent<AudioSource>();
                audioSource.clip = music;
                audioSource.playOnAwake = false;
                audioSource.loop = false;
                audioSource.spatialBlend = 1f;
                audioSource.dopplerLevel = 0f;
                audioSource.minDistance = 4f;
                audioSource.maxDistance = 25f;
            }

            audioSource.volume = mode == 2
                ? 0.5f * Mathf.Clamp01(velocity / Mathf.Max(startSpeed, 0.01f))
                : 0.5f;
            int sample = Mathf.Clamp((int)(elapsed * music.frequency), 0, music.samples - 1);
            if (!audioSource.isPlaying || audioTimeline != musicStartTicks)
            {
                audioSource.Stop();
                audioSource.timeSamples = sample;
                audioSource.Play();
                audioTimeline = musicStartTicks;
                nextAudioSync = Time.unscaledTime + AudioSyncInterval;
            }
            else if (Time.unscaledTime >= nextAudioSync)
            {
                nextAudioSync = Time.unscaledTime + AudioSyncInterval;
                if (Math.Abs(audioSource.timeSamples - sample) > music.frequency * AudioDriftTolerance)
                    audioSource.timeSamples = sample;
            }
        }

        private void OnDisable()
        {
            if (audioSource) audioSource.Stop();
            audioTimeline = 0;
            emptySince = -1f;
            physicsPoseInitialized = false;
        }

        public bool Toggle()
        {
            if (!view || !view.IsValid() || ZNet.instance == null) return false;
            ReadState();
            Player player = Player.m_localPlayer;
            Transform attach = player ? player.GetAttachPoint() : null;
            if (attach && attach.IsChildOf(pivot)) return false;
            if (mode == 2 || pendingButton) return false;

            if (view.IsOwner())
            {
                if (!TryToggle()) return false;
                SetButtonVisual(mode == 1);
            }
            else
            {
                pendingState = lastState;
                pendingButton = true;
                pendingButtonOn = mode == 0;
                pendingUntil = Time.unscaledTime + 0.75f;
                SetButtonVisual(pendingButtonOn);
                view.InvokeRPC(ToggleRpc);
            }
            return true;
        }

        private void SetButtonVisual(bool on)
        {
            buttonIsOn = on;
            if (offRenderer) offRenderer.enabled = !on;
            if (onButton)
            {
                onButton.gameObject.SetActive(on);
                if (onCollider) onCollider.enabled = false;
            }
        }

        private void ReceiveButtonClick(long sender)
        {
            PlayButtonClick();
        }

        private void PlayButtonClick()
        {
            if (!offButton || ZNetScene.instance == null) return;
            // Reuse only the obliterator lever's actual mechanical click;
            // do not instantiate its thunder, spark or lightning effects.
            GameObject leverEffect = ZNetScene.instance.GetPrefab("vfx_lever");
            if (!leverEffect)
            {
                GameObject obliterator = ZNetScene.instance.GetPrefab("incinerator");
                Incinerator incinerator = obliterator ? obliterator.GetComponent<Incinerator>() : null;
                if (incinerator != null)
                    foreach (var effect in incinerator.m_leverEffects.m_effectPrefabs)
                        if (effect.m_prefab && effect.m_prefab.name == "vfx_lever")
                        {
                            leverEffect = effect.m_prefab;
                            break;
                        }
            }
            ZSFX click = null;
            if (leverEffect)
                foreach (ZSFX candidate in leverEffect.GetComponentsInChildren<ZSFX>(true))
                    if (candidate.name == "sfx_lever")
                    {
                        click = candidate;
                        break;
                    }
            if (!click)
            {
                GameObject fallback = ZNetScene.instance.GetPrefab("sfx_gui_button");
                if (fallback) click = fallback.GetComponentInChildren<ZSFX>(true);
            }
            if (!click || click.m_audioClips == null || click.m_audioClips.Length == 0 || !click.m_audioClips[0]) return;

            if (!buttonAudio)
            {
                buttonAudio = offButton.gameObject.AddComponent<AudioSource>();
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

        public bool Running
        {
            get { return buttonIsOn; }
        }

        public bool Braking
        {
            get { return mode == 2; }
        }

        private void ReceiveSeat(long sender, bool seated, bool newSeat)
        {
            if (!view.IsOwner()) return;
            if (!seated)
            {
                riders.Remove(sender);
                if (riders.Count == 0) QueueEmptyBrake();
                return;
            }
            riders[sender] = Time.time + 3f;
            emptySince = -1f;
            if (!newSeat) return;
            ReadState();
            if (mode == 0)
                WriteState(1, ZNet.instance.GetTime().Ticks, startAngle, 0f);
        }

        private void ReceiveToggle(long sender)
        {
            TryToggle();
        }

        private bool TryToggle()
        {
            if (!view.IsOwner()) return false;
            RemoveExpiredRiders();
            if (riders.Count != 0) return false;
            // A local rider can be seated before the first heartbeat was sent.
            Player local = Player.m_localPlayer;
            Transform attach = local ? local.GetAttachPoint() : null;
            if (attach && attach.IsChildOf(pivot)) return false;
            ReadState();
            long now = ZNet.instance.GetTime().Ticks;
            if (mode == 0) WriteState(1, now, startAngle, 0f);
            else if (mode == 1) BeginBrake(now);
            else return false;
            SetButtonVisual(mode == 1);
            // Only the owner broadcasts an accepted switch press. Every
            // nearby client (including the presser) plays the same click once.
            view.InvokeRPC(ZNetView.Everybody, ButtonClickRpc);
            return true;
        }

        private void QueueEmptyBrake()
        {
            if (emptySince < 0f) emptySince = Time.time;
        }

        private bool RemoveExpiredRiders()
        {
            expired.Clear();
            foreach (var rider in riders)
                if (rider.Value < Time.time) expired.Add(rider.Key);
            foreach (long rider in expired) riders.Remove(rider);
            return expired.Count > 0;
        }

        private void BeginBrake(long now)
        {
            if (mode != 1) return;
            float elapsed = Mathf.Max(0f, (float)((now - startTicks) / (double)TimeSpan.TicksPerSecond));

            float angle, velocity;
            Evaluate(elapsed, out angle, out velocity);
            WriteState(velocity > 0.001f ? 2 : 0, now, angle, velocity);
        }

        private void WriteState(int nextMode, long ticks, float angle, float speed)
        {
            if (!view.IsOwner()) return;
            if (nextMode != 2) emptySince = -1f;
            long trackStart = nextMode == 1 ? ticks : nextMode == 2 ? musicStartTicks : 0;
            string state = string.Format(Culture, "{0}|{1}|{2:R}|{3:R}|{4}",
                nextMode, ticks, Mathf.Repeat(angle, 360f), speed, trackStart);
            view.GetZDO().Set(StateKey, state);
            ReadState();
        }

        private void ReadState()
        {
            string state = view.GetZDO().GetString(StateKey, "");
            if (state == lastState) return;
            string[] values = state.Split('|');
            int m;
            long ticks;
            float angle, speed;
            if ((values.Length == 4 || values.Length == 5) && int.TryParse(values[0], out m) &&
                long.TryParse(values[1], out ticks) &&
                float.TryParse(values[2], NumberStyles.Float, Culture, out angle) &&
                float.TryParse(values[3], NumberStyles.Float, Culture, out speed))
            {
                mode = m; startTicks = ticks; startAngle = angle; startSpeed = speed;
                long trackStart;
                musicStartTicks = values.Length == 5 && long.TryParse(values[4], out trackStart)
                    ? trackStart : m == 1 ? ticks : m == 2 ? musicStartTicks : 0;
            }
            lastState = state;
        }

        private void Evaluate(float t, out float angle, out float velocity)
        {
            t = Mathf.Max(0f, t);
            angle = startAngle; velocity = 0f;
            if (mode == 1)
            {
                t = Mathf.Min(t, Duration);
                if (t <= Ramp)
                {
                    angle += Speed * t * t / (2f * Ramp);
                    velocity = Speed * t / Ramp;
                }
                else if (t < Duration - Ramp)
                {
                    angle += Speed * (t - Ramp / 2f);
                    velocity = Speed;
                }
                else
                {
                    float remaining = Duration - t;
                    angle += Distance - Speed * remaining * remaining / (2f * Ramp);
                    velocity = Speed * remaining / Ramp;
                }
            }
            else if (mode == 2)
            {
                t = Mathf.Min(t, Brake);
                angle += startSpeed * (t - t * t / (2f * Brake));
                velocity = startSpeed * (1f - t / Brake);
            }
        }
    }

    public sealed class CarouselButton : MonoBehaviour, Hoverable, Interactable
    {
        private CarouselRide Ride { get { return GetComponentInParent<CarouselRide>(); } }
        public string GetHoverName() { return "Christmas Carousel"; }
        public string GetHoverText()
        {
            CarouselRide ride = Ride;
            if (ride != null && ride.Braking) return GetHoverName() + "\nRide slowing down";
            return GetHoverName() + (ride != null && ride.Running
                ? "\n[<color=yellow><b>E</b></color>] Stop ride (when empty)"
                : "\n[<color=yellow><b>E</b></color>] Start ride (when empty)");
        }
        public float GetHoverOffset() { return 0f; }
        public bool Interact(Humanoid user, bool hold, bool alt) { return !hold && Ride != null && Ride.Toggle(); }
        public bool UseItem(Humanoid user, ItemDrop.ItemData item) { return false; }
    }
}
