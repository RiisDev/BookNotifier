using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices.JavaScript;
using System.Text;

namespace BookNotifier.Utilities
{
	public static class LanguageFeatures
	{
		public static bool TryFind<T>(this IEnumerable<T> source, Func<T, bool> predicate, out T? result)
		{
			foreach (T item in source)
			{
				if (!predicate(item)) continue;
				result = item;
				return true;
			}
			result = default;
			return false;
		}

		public static string ToBase64(this string input) => Convert.ToBase64String(Encoding.UTF8.GetBytes(input));

		[SuppressMessage("ReSharper", "ForCanBeConvertedToForeach")]
		[SuppressMessage("ReSharper", "LoopCanBeConvertedToQuery")]
		public static bool IsInt(this string input)
		{
			for (int curChar = 0; curChar < input.Length; curChar++)
				if (!char.IsAsciiDigit(input[curChar])) 
					return false;
			return true;
		}
	}
}
