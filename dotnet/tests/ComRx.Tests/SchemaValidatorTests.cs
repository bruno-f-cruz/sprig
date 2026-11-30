using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace ComRx.Tests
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
            Assert.AreEqual("", Check("StartRequest", "{\"frame_rate_hz\": 25}"));
            Assert.AreEqual("", Check("StartRequest", "{}"), "defaults: nothing is required");
            Assert.AreEqual("", Check("MeasureRequest", "{\"led\": \"uv\", \"duration_s\": 2}"));
            Assert.AreEqual("", Check("Empty", "{}"));
        }

        [TestMethod]
        public void ConstraintsTypesEnumsAndRequired()
        {
            StringAssert.Contains(Check("StartRequest", "{\"frame_rate_hz\": 500}"), "frame_rate_hz: 500 must be at most 100");
            StringAssert.Contains(Check("StartRequest", "{\"frame_rate_hz\": 0}"), "frame_rate_hz: 0 must be greater than 0");
            StringAssert.Contains(Check("StartRequest", "{\"frame_rate_hz\": \"fast\"}"), "frame_rate_hz: expected number, got string");
            StringAssert.Contains(Check("MeasureRequest", "{\"led\": \"purple\"}"), "led: \"purple\" is not one of");
            StringAssert.Contains(Check("LedPower", "{\"led\": \"red\"}"), "power_percent: required");
            StringAssert.Contains(Check("LedPower", "[]"), "<root>: expected object, got array");
        }

        [TestMethod]
        public void UnknownTypeIsReported()
        {
            StringAssert.Contains(Check("Nope", "{}"), "no type 'Nope'");
        }
    }
}
