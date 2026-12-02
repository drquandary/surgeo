using NUnit.Framework;
using Surgeo.Runtime;

namespace Surgeo.Tests
{
    /// <summary>
    /// The dissect world's piece count on plain arrays (option C): a held piece is a negative size, a sliver cut loose is
    /// left out, and a released block joins only what its own group's part holds (DissectWorld.PiecesSelfTest).
    /// </summary>
    public class DissectWorldPiecesTests
    {
        [Test]
        public void PiecesSelfTest_IsOk() => Assert.AreEqual("ok", DissectWorld.PiecesSelfTest());

        /// <summary>The rules of the tube, floater and shaft checks (-surgeo-selfcheck-pieces) on the same plain arrays.</summary>
        [Test]
        public void PieceChecksSelfTest_IsOk() => Assert.AreEqual("ok", DissectWorld.PieceChecksSelfTest());
    }
}
