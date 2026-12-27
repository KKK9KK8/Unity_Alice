using UnityEngine;

namespace Slime
{
    public enum CameraOcclusion { Block, Dither, Ignore }

    // One policy per collider owner. Unmarked scenery and disabled policies block.
    [DisallowMultipleComponent]
    public sealed class CameraOccluder : MonoBehaviour
    {
        [SerializeField, Tooltip("Block keeps the camera on the player's side. Dither reveals the slime locally. Ignore only skips the camera cast.")]
        private CameraOcclusion mode;
        internal static readonly int Dither = Shader.PropertyToID("_CameraDither");
        private MaterialPropertyBlock _block;
        private CameraOcclusion _applied;
        private bool _started;

        public CameraOcclusion Mode
        {
            get => mode;
            set
            {
                mode = value;
                if (_started && isActiveAndEnabled && _applied != mode) Refresh();
            }
        }

        internal bool AllowsCamera => isActiveAndEnabled && mode != CameraOcclusion.Block;
        internal bool UsesDither => isActiveAndEnabled && mode == CameraOcclusion.Dither &&
            !(TryGetComponent<CorrodibleMetal>(out var piece) && piece.IsCarried);

        // Procedural objects finish attaching their meshes after AddComponent.
        private void Start()
        {
            _started = true;
            Refresh();
        }

        private void OnEnable()
        {
            if (_started) Refresh();
        }

        private void OnDisable()
        {
            if (_started && _applied == CameraOcclusion.Dither) Refresh();
        }

#if UNITY_EDITOR
        private void Update()
        {
            if (_applied != mode) Refresh();
        }
#endif

        public void Refresh()
        {
            _applied = mode;
            _block ??= new MaterialPropertyBlock();
            float dither = UsesDither ? 1f : 0f;
            foreach (var surface in GetComponentsInChildren<Renderer>(true))
            {
                // A separate child collider owns its own policy, including the default.
                if (surface.GetComponentInParent<Collider>(true)?.gameObject != gameObject) continue;
                surface.GetPropertyBlock(_block);
                _block.SetFloat(Dither, dither);
                surface.SetPropertyBlock(_block);
            }
        }
    }
}
