using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BookNotifier.Services;
using BookNotifier.Utilities;

namespace BookNotifier.Integrations.RoyalRoad
{
	internal partial class RoyalRoadClient(int userId)
	{
		private record RoyalRoadBook(string Title, string Url, List<RoyalRoadChapter> Chapters, string? CoverUrl, string Status);

		private record RoyalRoadChapter(
			[property: JsonPropertyName("title")] string Title,
			[property: JsonPropertyName("isUnlocked")] bool? IsUnlocked,
			[property: JsonPropertyName("url")] string Url,
			[property: JsonPropertyName("date")] DateTime? ReleaseDate
		);

		private readonly string _sessionId = $"booknot-royalroad-{Guid.NewGuid():N}";

		public async Task RunAsync()
		{
			try
			{
				Log("[royalroad] Creating flaresolver session...");
				await Program.FlareClient.InitiateSession(_sessionId);
				await RunCheckAsync();
			}
			finally
			{
				await Program.FlareClient.DestroySessionAsync(_sessionId);
			}
		}

		private async Task RunCheckAsync()
		{
			Log($"[royalroad] Fetching Books for {userId}...");
			List<RoyalRoadBook> currentBooks = await FetchAllFavouritesAsync();
			Log($"[royalroad] Grabbed {currentBooks.Count} books...");

			List<RoyalRoadKnownFiction> knownFictions = await FileStoreService.LoadRoyalRoadAsync();
			
			bool isFirstRun = knownFictions.Count == 0;

			Log($"[royalroad] Cached books: {knownFictions.Count}, IsFirstRun: {isFirstRun}");

			// Keyed by numeric ID: URLs embed the title slug, which changes when an author renames a fiction.
			Dictionary<string, RoyalRoadKnownFiction> knownById = knownFictions.ToDictionary(static f => FictionId(f.Url), StringComparer.OrdinalIgnoreCase);

			List<RoyalRoadKnownFiction> updatedFictions = [];

			foreach (RoyalRoadBook book in currentBooks)
			{
				string normalizedUrl = NormalizeUrl(book.Url);

				List<RoyalRoadKnownChapter> currentChapters = book.Chapters
					.Where(static c => c.IsUnlocked != false)
					.Select(static c => new RoyalRoadKnownChapter
					{
						Title = c.Title.Trim(),
						Url = $"https://www.royalroad.com{c.Url}",
						ReleasedAt = c.ReleaseDate
					})
					.ToList();

				if (!knownById.TryGetValue(FictionId(normalizedUrl), out RoyalRoadKnownFiction? knownFiction))
				{
					// Brand-new fiction
					if (!isFirstRun)
					{
						Log($"[royalroad] New Book Detected: {book.Title}");
						await NotificationService.SendNewRoyalRoadFictionAsync(book.Title, normalizedUrl);
					}

					updatedFictions.Add(new RoyalRoadKnownFiction
					{
						Title = book.Title.Trim(),
						Url = normalizedUrl,
						Chapters = currentChapters,
						CoverUrl = book.CoverUrl,
						Status = book.Status
					});

					continue;
				}

				// Known fiction — diff chapters
				HashSet<string> knownChapterIds = knownFiction.Chapters
					.Select(static c => ChapterId(c.Url))
					.ToHashSet(StringComparer.OrdinalIgnoreCase);

				List<RoyalRoadKnownChapter> newChapters = currentChapters
					.Where(c => !knownChapterIds.Contains(ChapterId(c.Url)))
					.ToList();

				foreach (RoyalRoadKnownChapter chapter in newChapters.Where(_ => !isFirstRun))
				{
					Log($"[royalroad] New chapter released: {chapter.Title}");
					await NotificationService.SendNewRoyalRoadChapterAsync(book.Title, normalizedUrl, chapter.Title, chapter.Url);
				}

				updatedFictions.Add(knownFiction with
				{
					Title = book.Title.Trim(),
					Url = normalizedUrl,
					Chapters = currentChapters,
					CoverUrl = book.CoverUrl ?? knownFiction.CoverUrl,
					Status = book.Status
				});
			}

			// A book missing from this fetch is more likely a failed/empty request than a real
			// unfavourite — keep the cached entry instead of silently dropping it.
			HashSet<string> fetchedIds = currentBooks.Select(static b => FictionId(b.Url)).ToHashSet(StringComparer.OrdinalIgnoreCase);

			foreach (RoyalRoadKnownFiction missing in knownFictions.Where(f => !fetchedIds.Contains(FictionId(f.Url))))
			{
				LogError($"[royalroad] '{missing.Title}' missing from this fetch, keeping cached entry.");
				updatedFictions.Add(missing);
			}

			await FileStoreService.SaveRoyalRoadAsync(updatedFictions);
		}
		
		private async Task<List<RoyalRoadBook>> FetchAllFavouritesAsync()
		{
			List<string> favouriteUrls = await GetFavouriteUrlsAsync();

			List<RoyalRoadBook> books = [];

			foreach (string url in favouriteUrls)
			{
				RoyalRoadBook? book = await GetBookAsync(url);

				if (book is not null)
					books.Add(book);
			}

			return books;
		}

		private async Task<List<string>> GetFavouriteUrlsAsync(int page = 1)
		{
			List<string> favourites = [];

			// GetSolver throws once its retries are exhausted, failing the run before any state is saved.
			(string responseContent, _, _) = await Program.FlareClient.GetSolver($"https://www.royalroad.com/profile/{userId}/favorites?page={page}", _sessionId);

			MatchCollection bookMatches = BookFavouriteRegex().Matches(responseContent);

			foreach (Match match in bookMatches)
				favourites.Add($"https://www.royalroad.com{match.Groups[1].Value}");

			if (page != 1) return favourites;

			MatchCollection paginationMatches = FavouritePageRegex().Matches(responseContent);

			HashSet<string> otherPages = paginationMatches
				.Select(static m => m.Value)
				.Select(pageUrl => pageUrl[(pageUrl.IndexOf('=') + 1)..])
				.Where(pageNumber => pageNumber != "1")
				.ToHashSet();

			foreach (string pageNumber in otherPages)
			{
				List<string> pageResults = await GetFavouriteUrlsAsync(int.Parse(pageNumber));

				favourites.AddRange(pageResults);
			}

			return favourites;
		}

		private async Task<RoyalRoadBook?> GetBookAsync(string url)
		{
			string responseContent;
			try
			{
				(responseContent, _, _) = await Program.FlareClient.GetSolver(url, _sessionId);
			}
			catch (Exception ex)
			{
				LogError($"[royalroad] Failed to get book {url}: {ex.Message}");
				return null;
			}

			Match titleMatch = BookTitleRegex().Match(responseContent);

			if (!titleMatch.Success)
			{
				LogError($"[royalroad] Failed to parse title for: {url}");
				return null;
			}

			Match chaptersMatch = ChapterRegex().Match(responseContent);

			if (!chaptersMatch.Success)
			{
				LogError($"[royalroad] Failed to parse chapters for: {url}");
				return null;
			}

			List<RoyalRoadChapter>? chapters = JsonSerializer.Deserialize<List<RoyalRoadChapter>>(chaptersMatch.Groups[1].Value);

			if (chapters is null)
			{
				LogError($"[royalroad] Failed to deserialize chapters for: {url}");
				return null;
			}

			string title = titleMatch.Groups[1].Value.Trim();

			string? coverUrl = BookCoverRegex().Match(responseContent) is { Success: true } coverMatch
				? coverMatch.Groups[1].Value
				: null;

			string status = BookStatusRegex().Matches(responseContent)
				.Select(static m => m.Groups[1].Value.Trim())
				.FirstOrDefault(static s => KnownStatuses.Contains(s))
				?.ToLowerInvariant() ?? "unknown";

			// A "stub" (content pulled for exclusivity elsewhere) can still be actively releasing new
			// chapters on RoyalRoad — flag that distinctly from a stub that's gone quiet.
			if (status == "stub" && chapters.Max(static c => c.ReleaseDate) is { } latest &&
			    DateTime.UtcNow - latest <= TimeSpan.FromDays(21))
			{
				status = "stub/ongoing";
			}

			return new RoyalRoadBook(title, url, chapters, coverUrl, status);
		}

		private static readonly HashSet<string> KnownStatuses = new(StringComparer.OrdinalIgnoreCase)
		{
			"ONGOING", "HIATUS", "STALLED", "COMPLETED", "DROPPED", "STUB"
		};
		
		private static string FictionId(string url) => FictionIdRegex().Match(url) is { Success: true } m ? m.Groups[1].Value : url;

		private static string ChapterId(string url) => ChapterIdRegex().Match(url) is { Success: true } m ? m.Groups[1].Value : url;

		private static string NormalizeUrl(string url)
		{
			Uri uri = new(url);
			return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
		}

		[GeneratedRegex(@"/fiction/(\d+)")]
		private static partial Regex FictionIdRegex();

		[GeneratedRegex(@"/chapter/(\d+)")]
		private static partial Regex ChapterIdRegex();

		[GeneratedRegex("""<a class="btn btn-default btn-outline" href="(.+)">View Page<\/a>""", RegexOptions.Compiled)]
		private partial Regex BookFavouriteRegex();

		[GeneratedRegex("""window\.chapters\s*=\s*(\[.*?\]);""", RegexOptions.Compiled)]
		private partial Regex ChapterRegex();

		[GeneratedRegex("""<meta\s+name="twitter:title"\s+content="([^"]+)""", RegexOptions.Compiled)]
		private partial Regex BookTitleRegex();

		[GeneratedRegex("""<img\s+class="thumbnail inline-block"\s+data-type="cover"[^>]*\ssrc="([^"]+)""", RegexOptions.Compiled)]
		private partial Regex BookCoverRegex();

		// Some status spans wrap the text in a further <i> info-icon tag (e.g. "STUB"), so this only
		// anchors on the leading word rather than requiring an immediate closing </span>.
		[GeneratedRegex("""<span class="label label-default label-sm bg-blue-hoki"[^>]*>\s*([A-Za-z]+)""", RegexOptions.Compiled)]
		private partial Regex BookStatusRegex();

		[GeneratedRegex("""\/profile\/\d+\/favorites\?page=\d+""", RegexOptions.Compiled)]
		private partial Regex FavouritePageRegex();
	}
}