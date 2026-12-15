#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityMCP.Runtime;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace UnityMCP.Tests
{
    public class PhysicsEventTraceTests
    {
        static PhysicsEventTrace.Session NewSession(Func<double> clock=null) =>
            new PhysicsEventTrace.Session(new Map { ["targetId"]="actor",["otherId"]="zone" },null,null,2,clock ?? (()=>0));
        static Map Expect(string kind="trigger",int ticks=1) =>
            new Map { ["kind"]=kind,["enter"]=1,["stay"]=0,["exit"]=1,["ticks"]=ticks };
        static Map Finish(PhysicsEventTrace.Session session,Map expect) => (Map)session.Finish(expect)["assertion"];

        [TestCase("trigger")]
        [TestCase("collision")]
        public void OneTickPairRetainsIdentitiesAndOrderAcrossPages(string kind)
        {
            var s=NewSession();
            s.Advance();
            s.Record(kind,"enter");
            s.Advance();
            s.Record(kind,"exit");
            var first=s.Read(0,1);
            Assert.AreEqual(true,first["more"]);
            var second=s.Read((int)first["nextAfterSeq"],1);
            var enter=((Map[])first["entries"])[0];
            var exit=((Map[])second["entries"])[0];
            Assert.AreEqual("enter",enter["phase"]);
            Assert.AreEqual("exit",exit["phase"]);
            Assert.AreEqual("actor",enter["targetId"]);
            Assert.AreEqual("zone",exit["otherId"]);
            Assert.AreEqual(1,(int)exit["tick"]-(int)enter["tick"]);
            Assert.AreEqual("passed",Finish(s,Expect(kind))["status"]);
            s.Record(kind,"stay");
            Assert.AreEqual(2,s.Status()["lastSeq"]);
            Assert.AreEqual("failed",Finish(s,Expect(kind,2))["status"]);
            Assert.Throws<PlayerCommandException>(()=>s.Read(3,1));
        }

        [Test]
        public void CountAloneCannotEstablishOrderedCrossingAndMalformedExpectationDoesNotStop()
        {
            var s=NewSession();
            s.Advance();
            s.Record("trigger","exit");
            s.Advance();
            s.Record("trigger","enter");
            var bad=Expect();
            bad["exit"]=2;
            Assert.Throws<PlayerCommandException>(()=>s.Finish(bad));
            Assert.AreEqual(true,s.Status()["active"]);
            Assert.AreEqual("failed",Finish(s,Expect())["status"]);
        }

        [Test]
        public void EvictionExpiryOrNoSimulationMakesAnAssertionInconclusive()
        {
            var s=NewSession();
            s.Advance();
            for (int i=0;i<130;i++) s.Record("collision","stay");
            s.Record("trigger","enter");
            s.Advance();
            s.Record("trigger","exit");
            Assert.AreEqual(4,s.Read(0,32)["missed"]);
            Assert.AreEqual(4,s.Status()["dropped"]);
            Assert.AreEqual("inconclusive",Finish(s,Expect())["status"]);
            Assert.AreEqual("inconclusive",Finish(NewSession(),Expect())["status"]);
            double time=0;
            var expired=NewSession(()=>time);
            expired.Advance();
            time=3;
            expired.Check();
            Assert.AreEqual("expired",expired.Reason);
            Assert.AreEqual("inconclusive",Finish(expired,Expect())["status"]);
        }

        [Test]
        public void StopDetachesOnlyTheObserverAndDoesNotMutateTheTarget()
        {
            var actor=new GameObject("McpPhysicsObservation");
            try
            {
                var s=NewSession();
                s.Observer=actor.AddComponent<PhysicsTraceObserver>();
                s.Observer.Trace=s;
                s.Stop("stopped");
                Assert.IsTrue(actor.GetComponent<PhysicsTraceObserver>()==null);
                Assert.IsTrue(actor.activeSelf);
                Assert.AreEqual(Vector3.zero,actor.transform.position);
            }
            finally { UnityEngine.Object.DestroyImmediate(actor); }
        }

        [Test]
        public void EditorRequiresPlayAndRejectsBadTraceArguments()
        {
            var args=new Map { ["action"]="start",["target"]="/Actor",["other"]="/Gate",["dimension"]="3d" };
            Assert.AreEqual("PLAY_MODE_REQUIRED",((Map)PhysicsEventTraceTools.Run(args))["code"]);
            Assert.AreEqual("PLAY_MODE_REQUIRED",Assert.Throws<PlayerCommandException>(()=>PhysicsEventTrace.Command(args)).Code);
            args["seconds"]=1.5;
            Assert.AreEqual("INVALID_ARGS",Assert.Throws<PlayerCommandException>(()=>PhysicsEventTrace.Command(args)).Code);
            Assert.AreEqual("TRACE_SESSION_MISMATCH",Assert.Throws<PlayerCommandException>(()=>
                PhysicsEventTrace.Command(new Map { ["action"]="stop",["session"]="invalid" })).Code);
        }
    }
}
#endif
