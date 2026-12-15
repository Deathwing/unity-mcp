#if UNITY_EDITOR
using NUnit.Framework;
using UnityEngine;

namespace UnityMCP.Tests
{
    public class PhysicsValidationSafetyTests
    {
        [Test]
        public void IsolationCopiesRuntimeVelocitiesAfterSerializedSettings()
        {
            var original=new GameObject("PhysicsSource");
            var duplicate=new GameObject("PhysicsClone");
            try
            {
                var source=original.AddComponent<Rigidbody>();
                var clone=duplicate.AddComponent<Rigidbody>();
                source.useGravity=false;
#if UNITY_6000_0_OR_NEWER
                source.linearVelocity=new Vector3(2,3,4);
#else
                source.velocity=new Vector3(2,3,4);
#endif
                source.angularVelocity=new Vector3(.2f,.3f,.4f);
                source.WakeUp();
                UnityEditor.EditorUtility.CopySerialized(source,clone);
                PhysicsTools.CopyRuntimeState(source,clone);
#if UNITY_6000_0_OR_NEWER
                Assert.That(clone.linearVelocity,Is.EqualTo(source.linearVelocity));
#else
                Assert.That(clone.velocity,Is.EqualTo(source.velocity));
#endif
                Assert.That(clone.angularVelocity,Is.EqualTo(source.angularVelocity));
                Assert.That(clone.IsSleeping(),Is.EqualTo(source.IsSleeping()));
            }
            finally
            {
                Object.DestroyImmediate(duplicate);
                Object.DestroyImmediate(original);
            }
        }
    }
}
#endif
