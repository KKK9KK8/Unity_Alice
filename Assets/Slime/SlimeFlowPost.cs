using UnityEngine;

namespace Slime
{
    // The invisible steering sphere may cross this post. The fluid, carried
    // objects and every other PhysX body still collide with its full shape.
    [DisallowMultipleComponent, RequireComponent(typeof(BoxCollider))]
    public sealed class SlimeFlowPost : MonoBehaviour
    {
        [Tooltip("Horizontal distance kept between particle centres and the solid post, in world units.")]
        [Range(.045f, .1f)] public float clearance = .05f;
        private BoxCollider _post;
        private Collider _player;

        private void OnEnable()
        {
            var simulation = GetComponentInParent<Slime_PBF>();
            if (!simulation || !simulation.trans) return;
            _post = GetComponent<BoxCollider>();
            if (simulation.trans.TryGetComponent(out Collider player) && !Physics.GetIgnoreCollision(_post, player))
            {
                _player = player;
                Physics.IgnoreCollision(_post, player);
            }
        }

        private void OnDisable()
        {
            if (_post && _player) Physics.IgnoreCollision(_post, _player, false);
            _player = null;
        }
    }
}
