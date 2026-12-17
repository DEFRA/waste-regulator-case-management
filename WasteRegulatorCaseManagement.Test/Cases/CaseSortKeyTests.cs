using WasteRegulatorCaseManagement.Cases;

namespace WasteRegulatorCaseManagement.Test.Cases;

public class CaseSortKeyTests
{
	[Theory]
	[InlineData(null, null)]
	[InlineData("", null)]
	[InlineData("Acme Packaging Ltd", "acme packaging ltd")]
	[InlineData("ÉCLAIR LTD", "eclair ltd")]
	[InlineData("éclair ltd", "eclair ltd")]
	[InlineData("e\u0301clair ltd", "eclair ltd")]
	[InlineData("Gwŷn Tŵr", "gwyn twr")]
	[InlineData("Łukasz Ørsted", "lukasz orsted")]
	[InlineData("Æther Straße", "aether strasse")]
	[InlineData("Đorđe Guðrún", "dorde gudrun")]
	[InlineData("Œuvre Þór", "oeuvre thor")]
	[InlineData("Işıl", "isil")]
	[InlineData("Île-de-France №1", "ile-de-france no1")]
	public void From_drops_case_and_accents(string? value, string? expected)
	{
		CaseSortKey.From(value).Should().Be(expected);
	}
}
