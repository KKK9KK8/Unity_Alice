using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace Slime
{
    // Two independent contact envelopes. A variable number of colliders or
    // fragments never increases the number of voices or draw calls.
    internal sealed class SlimeReactions
    {
        private static readonly int[] Points = { Shader.PropertyToID("_WetPoint"), Shader.PropertyToID("_WetPointB") };
        private static readonly int[] Lights = { Shader.PropertyToID("_WetLight"), Shader.PropertyToID("_WetLightB") };
        private static readonly int Clock = Shader.PropertyToID("_ReactionTime");
        private static readonly string[] Sounds = { "SlimeOxidation", "SlimeEtching", "SlimeCopper" };

        private sealed class Body
        {
            public float3 Spent, Hit, Normal, Position, Hue, Gains;
            public float Peak, Light, Carry;
            public readonly AudioSource[] Voices = new AudioSource[3];
            public Transform Emitter;
        }

        private struct Mote
        {
            public float3 Origin;
            public float Born;
            public float3 Drift;
            public float Life;
            public float4 Style;
        }

        private readonly Body[] _bodies = { new(), new() };
        private readonly Mote[] _motes = new Mote[96];
        private readonly Material _material;
        private readonly ComputeBuffer _buffer;
        private Unity.Mathematics.Random _rng = new(0x3a81c25du);
        private int _count;
        private bool _dirty, _paused;
        private Bounds _bounds;

        internal int ParticleCount => _count;
        internal float Glow => _bodies[0].Light + _bodies[1].Light;
        internal float Volume { get; private set; }

        internal SlimeReactions(Transform root)
        {
            var shader = Resources.Load<Shader>("SlimeReaction");
            if (shader && shader.isSupported)
            {
                _material = new Material(shader);
                _buffer = new ComputeBuffer(_motes.Length, 48);
                _material.SetBuffer("_Motes", _buffer);
            }
            foreach (var body in _bodies)
            {
                body.Emitter = new GameObject("Metal contact").transform;
                body.Emitter.SetParent(root, false);
                for (int i = 0; i < Sounds.Length; i++)
                {
                    var source = body.Emitter.gameObject.AddComponent<AudioSource>();
                    body.Voices[i] = source;
                    source.playOnAwake = false;
                    source.clip = Resources.Load<AudioClip>(Sounds[i]);
                    source.loop = true;
                    source.volume = 0;
                    source.spatialBlend = .92f;
                    source.dopplerLevel = 0;
                    source.rolloffMode = AudioRolloffMode.Linear;
                    source.minDistance = 4f;
                    source.maxDistance = 16f;
                }
            }
        }

        internal void BeginStep()
        {
            foreach (var body in _bodies)
            {
                body.Spent = 0;
                body.Peak = 0;
            }
        }

        internal void Record(int index, float3 spent, in MetalContact metal, in ReactionContact patch)
        {
            float cost = math.csum(spent);
            if (cost <= 0 || patch.Count == 0) return;
            var body = _bodies[index];
            body.Spent += spent;
            // A centroid between two distant plates can float in mid-air.
            // Anchor to the most active piece and include the entire dose.
            if (cost <= body.Peak) return;
            body.Peak = cost;
            float3 hit = patch.Point / patch.Count;
            float3 normal = patch.Normal;
            if (metal.Oriented)
            {
                hit = metal.ToWorld(hit);
                normal = math.rotate(metal.Rotation, normal);
            }
            body.Hit = hit * PBF_Utils.Scale;
            body.Normal = math.normalizesafe(normal, new float3(0,1,0));
        }

        internal void EndStep(float dt)
        {
            if (Glow == 0 && Volume == 0 && _bodies[0].Peak == 0 && _bodies[1].Peak == 0) return;
            Volume = 0;
            foreach (var body in _bodies)
            {
                float use = math.csum(body.Spent);
                float3 mix = use > 0 ? body.Spent / use : float3.zero;
                float intensity = use > 0 ? .22f + .78f * math.sqrt(use / (use + 2.5f * dt)) : 0;
                if (use > 0)
                {
                    float3 velocity = body.Light > 0 ? (body.Hit - body.Position) / dt : float3.zero;
                    velocity *= math.min(.68f, 1.3f / math.max(.01f, math.length(velocity)));
                    body.Position = body.Hit;
                    body.Emitter.position = body.Hit;
                    float3 hue = new float3(1f,.22f,.035f) * mix.x + new float3(.92f,.88f,.18f) * mix.y +
                                 new float3(.03f,.67f,1f) * mix.z;
                    body.Hue = math.lerp(body.Hue, hue, body.Light > 0 ? math.saturate(dt * 15) : 1f);
                    body.Carry += intensity * dt * math.dot(mix, new float3(38, 48, 41));
                    while (body.Carry >= 1f)
                    {
                        body.Carry -= 1f;
                        float pick = _rng.NextFloat();
                        Spawn(body, velocity, pick < mix.x ? 0 : pick < 1f - mix.z ? 1 : 2);
                    }
                }
                else body.Carry = 0;
                body.Light = Mathf.MoveTowards(body.Light, intensity, dt * (use > 0 ? 9f : 5f));
                for (int i = 0; i < 3; i++)
                {
                    var voice = body.Voices[i];
                    float gain = .32f * intensity * math.sqrt(mix[i]);
                    float previous = body.Gains[i];
                    if (gain == previous || !voice.clip) { Volume += previous; continue; }
                    if (previous == 0)
                    {
                        voice.time = _rng.NextFloat(0f, voice.clip.length * .9f);
                        voice.pitch = _rng.NextFloat(.96f, 1.04f);
                        voice.Play();
                    }
                    float level = Mathf.MoveTowards(previous, gain, dt * (gain > 0 ? 4f : 1.7f));
                    voice.volume = body.Gains[i] = level;
                    Volume += level;
                    if (level == 0) voice.Stop();
                }
            }
        }

        internal void ApplyLight(MaterialPropertyBlock block)
        {
            for (int i = 0; i < _bodies.Length; i++)
            {
                var body = _bodies[i];
                if (body.Light <= 0) continue;
                float pulse = 1f + .10f * math.sin(Time.time * 11 + i) + .06f * math.sin(Time.time * 23);
                float3 p = body.Position + body.Normal * .09f;
                float3 c = body.Hue * (body.Light * pulse * .36f);
                block.SetVector(Points[i], new Vector4(p.x,p.y,p.z,1));
                block.SetVector(Lights[i], new Vector4(c.x,c.y,c.z,1));
            }
        }

        private void Spawn(Body body, float3 velocity, int kind)
        {
            if (_count >= _motes.Length || !_material) return;
            // Vapour, bubble, copper flake, blue vapour, ember, acid mist.
            float roll = _rng.NextFloat();
            int style = kind == 0 ? (roll < .63f ? 0 : 4) :
                        kind == 1 ? (roll < .78f ? 1 : 5) : (roll < .58f ? 2 : 3);
            bool mist = style == 0 || style == 3 || style == 5;
            float3 n = body.Normal, jitter = _rng.NextFloat3Direction();
            float3 across = jitter - n * math.dot(n, jitter);
            float3 start = body.Hit + n * _rng.NextFloat(.08f,.18f) + across * _rng.NextFloat(.04f,.26f);
            float size = mist ? _rng.NextFloat(.17f,.33f) : _rng.NextFloat(.027f,.068f);
            float3 drift = velocity + across * .22f + n * _rng.NextFloat(.1f,.45f);
            drift.y += mist ? _rng.NextFloat(.72f,1.14f) : _rng.NextFloat(.75f,1.45f);
            _motes[_count++] = new Mote
            {
                Origin = start, Born = Time.fixedTime, Drift = drift,
                Life = mist ? _rng.NextFloat(.55f,.88f) : _rng.NextFloat(.36f,.65f),
                Style = new float4(style, size, _rng.NextFloat(0, 6.28f), _rng.NextFloat(.72f,1))
            };
            _dirty = true;
        }

        internal void Draw()
        {
            // The GM panel stops FixedUpdate. Pause these loops locally so
            // inspection doesn't leave an indefinite hiss or mute other audio.
            bool pause = Time.timeScale == 0f;
            if (pause != _paused)
            {
                _paused = pause;
                foreach (var body in _bodies)
                    foreach (var voice in body.Voices)
                        if (pause) voice.Pause(); else voice.UnPause();
            }
            if (_count == 0) return;
            float now = Time.time;
            for (int i = _count - 1; i >= 0; i--)
            {
                if (now < _motes[i].Born + _motes[i].Life) continue;
                _motes[i] = _motes[--_count];
                _dirty = true;
            }
            if (_count == 0) return;
            if (_dirty)
            {
                _dirty = false;
                _bounds = new Bounds(_motes[0].Origin, Vector3.zero);
                for (int i = 1; i < _count; i++) _bounds.Encapsulate(_motes[i].Origin);
                _bounds.Expand(4f);
                _buffer.SetData(_motes, 0, 0, _count);
            }
            _material.SetFloat(Clock, now);
            Graphics.DrawProcedural(_material, _bounds, MeshTopology.Triangles, 6, _count,
                null, null, ShadowCastingMode.Off, false);
        }

        internal void Reset()
        {
            BeginStep();
            _count = 0;
            Volume = 0;
            foreach (var body in _bodies)
            {
                body.Carry = body.Light = 0;
                body.Gains = float3.zero;
                foreach (var voice in body.Voices)
                {
                    if (!voice) continue;
                    voice.Stop();
                    voice.volume = 0;
                }
            }
        }

        internal void Dispose()
        {
            _buffer?.Release();
            if (_material) Object.Destroy(_material);
            foreach (var body in _bodies)
                if (body.Emitter) Object.Destroy(body.Emitter.gameObject);
        }
    }
}
