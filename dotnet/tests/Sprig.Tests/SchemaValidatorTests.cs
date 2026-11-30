using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace Sprig.Tests
{
    /// <summary>The server-side checks against the manifest's schemas (the spec format's JSON Schema subset).</summary>
    [TestClass]
    public class SchemaValidatorTests
    {
        static readonly SchemaValidator Validator = new SchemaValidator(JObject.Parse(Examples.Fip.FipProtocolInfo.ManifestJson)["types"] as JObject);

        static string Check(string type, string json) => string.Join("; ", Validator.Validate(JToken.Parse(json), type));

        [TestMethod]
        public void ValidValuesPass()
        {
            Assert.AreEqual("", Check("StartRequest", "{\"FrameRateHz\": 25}"));
            Assert.AreEqual("", Check("StartRequest", "{}"), "defaults: nothing is required");
            Assert.AreEqual("", Check("MeasureRequest", "{\"Led\": \"uv\", \"DurationS\": 2}"));
            Assert.AreEqual("", Check("Empty", "{}"));
        }

        [TestMethod]
        public void ConstraintsTypesEnumsAndRequired()
        {
            StringAssert.Contains(Check("StartRequest", "{\"FrameRateHz\": 500}"), "FrameRateHz: 500 must be at most 100");
            StringAssert.Contains(Check("StartRequest", "{\"FrameRateHz\": 0}"), "FrameRateHz: 0 must be greater than 0");
            StringAssert.Contains(Check("StartRequest", "{\"FrameRateHz\": \"fast\"}"), "FrameRateHz: expected number, got string");
            StringAssert.Contains(Check("MeasureRequest", "{\"Led\": \"purple\"}"), "Led: \"purple\" is not one of");
            StringAssert.Contains(Check("LedPower", "{\"Led\": \"red\"}"), "PowerPercent: required");
            StringAssert.Contains(Check("LedPower", "[]"), "<root>: expected object, got array");
        }

        [TestMethod]
        public void UnknownTypeIsReported()
        {
            StringAssert.Contains(Check("Nope", "{}"), "no type 'Nope'");
        }
    }
}
