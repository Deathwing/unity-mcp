#if UNITY_EDITOR
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using Map = System.Collections.Generic.Dictionary<string, object>;
using static UnityMCP.Tests.PrefabAuthoringTests;

namespace UnityMCP.Tests
{
    public class LevelPlaytestAnalysisTests
    {
        static Map Sample(int ms,int frame,float x,float z=0)=>D(("ms",ms),("frame",frame),("kind","sample"),
            ("data",D(("position",D(("x",x),("y",20),("z",z))),("rotation",D(("x",0),("y",0),("z",0),("w",1))))));

        [Test]
        public void RepeatedStopsAndBlockedLandmarksRetainRunAndFrameEvidence()
        {
            var wall=GameObject.CreatePrimitive(PrimitiveType.Cube);
            try
            {
                wall.layer=30;
                wall.transform.position=new Vector3(0,21,5);
                wall.transform.localScale=new Vector3(1,5,1);
                var rows=L(Sample(0,12,0),Sample(1000,72,0),Sample(2000,132,0),Sample(3000,192,6));
                var result=Exec("validate_level",("action","playtest_analysis"),("runs",L(D(("id","a"),("events",rows)),D(("id","b"),("events",rows)))),
                    ("landmarks",L(D(("id","exit"),("position",L(0,21.6,10))))),("analysis",D(("layerMask",1<<30),
                    ("region",D(("min",L(0,20,0)),("max",L(8,24,4)))))));
                AssertOk(result);
                Assert.AreEqual(2,result["occupiedCells"]);
                var bottlenecks=(List<Map>)result["bottleneckCandidates"];
                Assert.AreEqual(1,bottlenecks.Count);
                Assert.AreEqual(2,bottlenecks[0]["runs"]);
                Assert.AreEqual(2,(double)bottlenecks[0]["longestSlowInterval"],1e-6);
                Assert.AreEqual(12,((List<Map>)bottlenecks[0]["evidence"])[0]["frame"]);
                var exit=((List<Map>)result["landmarks"])[0];
                Assert.AreEqual(6,exit["blockedSamples"]);
                Assert.AreEqual(2,exit["clearAndFacing"]);
                Assert.AreEqual(1.0,((Map)result["region"])["occupiedFraction"]);
            }
            finally { Object.DestroyImmediate(wall); }
        }

        [Test]
        public void RecorderGapsTeleportsAndMissingTargetsDoNotCreateTravelOrStalls()
        {
            var rows=L(Sample(0,1,0),D(("kind","gap")),Sample(1000,2,500),Sample(1200,3,-500),
                D(("kind","sample"),("ms",2000),("frame",4),("data",D(("targetMissing",true)))),Sample(2500,5,0),
                D(("kind","gap")),Sample(3000,6,0));
            var r=Exec("validate_level",("action","playtest_analysis"),("runs",L(D(("id","gaps"),("events",rows)))));
            AssertOk(r);
            var run=((List<Map>)r["runs"])[0];
            Assert.AreEqual(0,run["distance"]);
            Assert.AreEqual(0,run["observedSeconds"]);
            Assert.AreEqual(3,run["discontinuities"]);
            Assert.AreEqual(1,run["missingPositions"]);
            Assert.AreEqual(0,((List<Map>)r["bottleneckCandidates"]).Count);
            AssertError(Exec("validate_level",("action","playtest_analysis"),("runs",L(D(("id","bad"),
                ("events",L(Sample(100,2,0),Sample(50,1,0))))))),"INVALID_ARGS");
        }
    }
}
#endif
