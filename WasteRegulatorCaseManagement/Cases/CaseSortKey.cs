using System.Globalization;
using System.Text;

namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// Builds the keys stored on a <see cref="Case"/> for sorting by text.
/// MongoDB's <c>$toLower</c> only handles ASCII, so the key is built here and
/// stored with the case.
/// </summary>
internal static class CaseSortKey
{
	/// <summary>
	/// <paramref name="value"/> in lower case without accents, so that
	/// comparing keys by byte value puts <c>Élodie</c> between <c>Adam</c> and
	/// <c>Zoe</c>. <c>null</c> when there is no value to sort by.
	/// </summary>
	internal static string? From(string? value)
	{
		if (string.IsNullOrEmpty(value)) return null;

		// Decomposing splits an accented letter into the letter and its
		// accents, which are then dropped.
		var decomposed = value.Normalize(NormalizationForm.FormKD);
		var key = new StringBuilder(decomposed.Length);
		foreach (var character in decomposed)
		{
			if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark) continue;
			var lower = char.ToLowerInvariant(character);
			key.Append(BaseLetters(lower) ?? lower.ToString());
		}
		return key.ToString();
	}

	// Letters that Unicode does not decompose into a base letter and a mark.
	private static string? BaseLetters(char lower) =>
		lower switch
		{
			'ł' => "l",
			'ø' => "o",
			'đ' or 'ð' => "d",
			'ı' => "i",
			'ß' => "ss",
			'æ' => "ae",
			'œ' => "oe",
			'þ' => "th",
			_ => null,
		};
}
