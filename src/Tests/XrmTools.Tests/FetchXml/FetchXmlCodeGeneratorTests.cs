namespace XrmTools.Tests.FetchXml;

using System.IO;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Language.Xml;
using Moq;
using XrmTools.FetchXml.CodeGen;
using XrmTools.Validation;
using XrmTools.Xrm.Generators;
using Xunit;

public class FetchXmlCodeGeneratorTests
{
    [Fact]
    public async Task TemplateModelKeepsLeadingSettingsAndUsesCleanFetchXml()
    {
        const string input = """
            <?xml version="1.0"?>
            <!-- fx.return_mode: single -->
            <fetch xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xsi:noNamespaceSchemaLocation="Fetch.xsd">
              <entity name="account">
                <filter>
                  <condition attribute="name" operator="eq" value="{{company:Contoso}}" />
                </filter>
              </entity>
            </fetch>
            <!-- fx.return_mode: multiple -->
            """;

        var model = await FetchXmlCodeGenerator.CreateTemplateModelAsync(Parser.ParseText(input));

        Assert.Equal("single", model.Settings["return_mode"]);
        Assert.DoesNotContain("fx.", model.Raw);
        Assert.DoesNotContain("noNamespaceSchemaLocation", model.Raw);
        Assert.Contains("{{company:Contoso}}", model.Raw);
        Assert.Equal("Contoso", (string)XElement.Parse(model.Defaulted).Element("entity")
            .Element("filter").Element("condition").Attribute("value"));
        Assert.Contains("value=\"{company}\"", model.Tokenized);
    }

    [Fact]
    public async Task CustomTemplateCanReadDocumentedSettingsVariable()
    {
        var document = Parser.ParseText("<!-- fx.return_mode: single --><fetch><entity name='account'/></fetch>");
        var model = await FetchXmlCodeGenerator.CreateTemplateModelAsync(document);
        var templatePath = Path.GetTempFileName();
        try
        {
            File.WriteAllText(templatePath, "{{ settings.return_mode }}|{{ model.settings.return_mode }}");
            var generator = new TemplatedCodeGenerator(Mock.Of<IValidationService>())
            {
                Config = new XrmCodeGenConfig
                {
                    DefaultNamespace = "Test",
                    InputFileName = "Query",
                    TemplateFilePath = templatePath,
                },
            };
            Assert.Equal("single|single", generator.GenerateCode(model));
        }
        finally
        {
            File.Delete(templatePath);
        }
    }
}
