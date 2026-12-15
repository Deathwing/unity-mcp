using UnityEngine;

namespace UnityMCP.Runtime
{
    [AddComponentMenu("")]
    internal sealed class PhysicsTraceObserver : MonoBehaviour
    {
        [System.NonSerialized] internal PhysicsEventTrace.Session Trace;
        // A cloned target must never start reporting to the original session.
        void Start() { if (Trace == null) Destroy(this); }
        void FixedUpdate() { Trace?.Advance(); }
        void OnDisable() { Trace?.Stop("detached"); }
#if UNITY_MCP_INSPECT_PHYSICS
        void OnTriggerEnter(Collider other) { Trace?.Observe(other,"trigger","enter"); }
        void OnTriggerStay(Collider other) { Trace?.Observe(other,"trigger","stay"); }
        void OnTriggerExit(Collider other) { Trace?.Observe(other,"trigger","exit"); }
        void OnCollisionEnter(Collision hit) { Trace?.Observe(hit.collider,"collision","enter"); }
        void OnCollisionStay(Collision hit) { Trace?.Observe(hit.collider,"collision","stay"); }
        void OnCollisionExit(Collision hit) { Trace?.Observe(hit.collider,"collision","exit"); }
#endif
#if UNITY_MCP_INSPECT_PHYSICS2D
        void OnTriggerEnter2D(Collider2D other) { Trace?.Observe(other,"trigger","enter"); }
        void OnTriggerStay2D(Collider2D other) { Trace?.Observe(other,"trigger","stay"); }
        void OnTriggerExit2D(Collider2D other) { Trace?.Observe(other,"trigger","exit"); }
        void OnCollisionEnter2D(Collision2D hit) { Trace?.Observe(hit.collider,"collision","enter"); }
        void OnCollisionStay2D(Collision2D hit) { Trace?.Observe(hit.collider,"collision","stay"); }
        void OnCollisionExit2D(Collision2D hit) { Trace?.Observe(hit.collider,"collision","exit"); }
#endif
    }
}
