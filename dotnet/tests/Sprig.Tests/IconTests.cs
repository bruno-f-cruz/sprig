using System;
using System.Reflection;
using Bonsai;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Sprig.Tests
{
    /// <summary>Bonsai nodes find the sprig icon: the namespace icon is embedded and generated types point at it.</summary>
    [TestClass]
    public class IconTests
    {
        const string NamespaceIcon = "Bonsai.Sprig.Bonsai.Sprig.svg";

        [TestMethod]
        public void NamespaceIconIsEmbedded()
        {
            CollectionAssert.Contains(typeof(Bonsai.Sprig.Reply).Assembly.GetManifestResourceNames(), NamespaceIcon);
        }

        [TestMethod]
        public void GeneratedTypesPointAtAnExistingIcon()
        {
            AssertIconResolves(typeof(Examples.Fip.CreateFipProtocolServer));
            AssertIconResolves(typeof(Examples.Fip.Subscribe));
            AssertIconResolves(typeof(Examples.Fip.StartReply));
            AssertIconResolves(typeof(Examples.Fip.SerializeToJson));
            AssertIconResolves(typeof(Examples.Fip.DeserializeFromJson));
            AssertIconResolves(typeof(Examples.Behavior.TaskState));
            AssertIconResolves(typeof(Examples.Behavior.Request));
            AssertIconResolves(typeof(Examples.Behavior.Publish));
            AssertIconResolves(typeof(Bonsai.Sprig.Monitor));
        }

        /// <summary>Resolves the icon the way Bonsai's ElementIcon does.</summary>
        static void AssertIconResolves(Type type)
        {
            var attribute = type.GetCustomAttribute<WorkflowElementIconAttribute>();
            Assert.IsNotNull(attribute, type.Name + " has no WorkflowElementIcon");
            var iconType = Type.GetType(attribute.TypeName);
            Assert.IsNotNull(iconType, attribute.TypeName);
            var resource = iconType.Namespace + "." + attribute.Name + ".svg";
            using (var stream = iconType.Assembly.GetManifestResourceStream(resource))
            {
                Assert.IsNotNull(stream, type.Name + ": no resource " + resource);
            }
        }
    }
}
