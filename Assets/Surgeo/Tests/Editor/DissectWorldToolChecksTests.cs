using NUnit.Framework;
using Surgeo.Runtime;

namespace Surgeo.Tests
{
    /// <summary>The geometry of the tool checks (-surgeo-selfcheck-tools): segment distances, the sectors round a shaft and the tunnel rule (DissectWorld.ToolChecksSelfTest).</summary>
    public class DissectWorldToolChecksTests
    {
        [Test]
        public void ToolChecksSelfTest_IsOk() => Assert.AreEqual("ok", DissectWorld.ToolChecksSelfTest());
    }
}
