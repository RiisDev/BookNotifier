using BookNotifier.Integrations.GoodReads;
using BookNotifier.Integrations.Literotica;
using BookNotifier.Integrations.RoyalRoad;
using System.Text.Encodings.Web;
using System.Text.Json;
using BookNotifier.Integrations.Ao3;
using BookNotifier.Integrations.ScribbleHub;

namespace BookNotifier.Services
{
	public static partial class FileStoreService
	{
		private static readonly JsonSerializerOptions JsonOptions = new()
		{
			AllowTrailingCommas = true,
			Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
			WriteIndented = true,
			IndentCharacter = '\t',
			IndentSize = 1
		};

		private static string DataDir => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data");

		private static string FilePath(string filename) => Path.Combine(DataDir, filename);

		private static async Task<T> ReadAsync<T>(string filename, T fallback) where T : class
		{
			string path = FilePath(filename);

			if (!File.Exists(path))
				return fallback;

			try
			{
				string json = await File.ReadAllTextAsync(path);
				return JsonSerializer.Deserialize<T>(json) ?? fallback;
			}
			catch
			{
				return fallback;
			}
		}

		private static async Task WriteAsync<T>(string filename, T data)
		{
			Directory.CreateDirectory(DataDir);
			await File.WriteAllTextAsync(FilePath(filename), JsonSerializer.Serialize(data, JsonOptions));
		}

		// Last finished run per notifier, so a container restart doesn't reset the recheck interval.
		// Loops run concurrently and share one file, so read-modify-write is serialised.
		private static readonly SemaphoreSlim ScheduleLock = new(1, 1);

		public static async Task<DateTimeOffset?> LoadLastRunAsync(string notifier)
		{
			await ScheduleLock.WaitAsync();
			try
			{
				Dictionary<string, DateTimeOffset> runs = await ReadAsync<Dictionary<string, DateTimeOffset>>("schedule.json", []);
				return runs.TryGetValue(notifier, out DateTimeOffset last) ? last : null;
			}
			finally { ScheduleLock.Release(); }
		}

		public static async Task SaveLastRunAsync(string notifier, DateTimeOffset when)
		{
			await ScheduleLock.WaitAsync();
			try
			{
				Dictionary<string, DateTimeOffset> runs = await ReadAsync<Dictionary<string, DateTimeOffset>>("schedule.json", []);
				runs[notifier] = when;
				await WriteAsync("schedule.json", runs);
			}
			finally { ScheduleLock.Release(); }
		}

		// One-time marker: caches written before the full author list (/author/list) was scraped only hold each
		// author's top 10, so the first full-list run must backfill silently instead of announcing every older book.
		private static string GoodReadsFullListMarker => FilePath("goodreads.fulllist");

		public static bool IsGoodReadsFullListBackfilled() => File.Exists(GoodReadsFullListMarker);

		public static void MarkGoodReadsFullListBackfilled()
		{
			Directory.CreateDirectory(DataDir);
			File.WriteAllText(GoodReadsFullListMarker, DateTimeOffset.UtcNow.ToString("o"));
		}

		public static Task<List<GoodReadsKnownBook>> LoadGoodReadsKnownBookRecordsAsync() =>
			ReadAsync<List<GoodReadsKnownBook>>("goodreads.json", []);

		public static Task SaveGoodReadsKnownBooksAsync(IEnumerable<GoodReadsKnownBook> books)
		{
			List<GoodReadsKnownBook> distinct = books
				.GroupBy(CreateGoodReadsKey)
				// Same book can arrive from the author page and the series page; prefer the series-tagged copy.
				.Select(g => g.OrderByDescending(x => x.SeriesName is not null).First())
				.OrderBy(x => x.AuthorName)
				.ThenBy(x => x.Title)
				.ToList();

			return WriteAsync("goodreads.json", distinct);
		}

		// Keyed by the numeric book ID in the URL (/book/show/<id>-slug): titles vary between the author
		// and series pages ("Title" vs "Title (Series #1)") and change on rename. Title is only a fallback.
		public static string CreateGoodReadsKey(GoodReadsKnownBook book) =>
			GoodReadsBookIdRegex().Match(book.Url) is { Success: true } m ? m.Groups[1].Value : $"{book.AuthorName}|{book.Title}";

		[System.Text.RegularExpressions.GeneratedRegex(@"/book/show/(\d+)")]
		private static partial System.Text.RegularExpressions.Regex GoodReadsBookIdRegex();

		public static Task<List<ScribbleSaveBookRoot>> LoadScribbleHubAsync() => ReadAsync<List<ScribbleSaveBookRoot>>("scribblehub.json", []);

		public static Task SaveScribbleHubAsync(IEnumerable<ScribbleReadingListStory> stories)
		{
			List<ScribbleSaveBookRoot> toSave = stories
				.Select(s => new ScribbleSaveBookRoot(
					s.Name,
					s.Link,
					s.Id,
					s.Chapters
						.Select(c => new ScribbleSaveChapter(c.Title, c.Link, c.Id, c.ReleasedAt))
						.ToList(),
					s.CoverUrl,
					s.Status
				))
				.ToList();

			return WriteAsync("scribblehub.json", toSave);
		}

		public static Task<LiteroticaKnownData> LoadLiteroticaAsync() => ReadAsync("literotica.json", new LiteroticaKnownData { Authors = [], Works = [] });

		public static Task SaveLiteroticaAsync(LiteroticaKnownData data)
		{
			LiteroticaKnownData sorted = data with
			{
				Works = data.Works
					.OrderBy(static w => w.Author, StringComparer.OrdinalIgnoreCase)
					.ThenBy(static w => w.Title, StringComparer.OrdinalIgnoreCase)
					.ToList()
			};

			return WriteAsync("literotica.json", sorted);
		}

		public static Task<List<Ao3ExistingWorkEntries>> LoadAo3Async() => ReadAsync<List<Ao3ExistingWorkEntries>>("ao3.json", []);

		public static Task SaveAo3Async(List<Ao3WorkEntry> workEntries) => WriteAsync("ao3.json", workEntries);

		public static Task<List<RoyalRoadKnownFiction>> LoadRoyalRoadAsync() => ReadAsync<List<RoyalRoadKnownFiction>>("royalroad.json", []);

		public static Task SaveRoyalRoadAsync(IEnumerable<RoyalRoadKnownFiction> fictions)
		{
			List<RoyalRoadKnownFiction> distinct = fictions
				.GroupBy(static f => f.Url, StringComparer.OrdinalIgnoreCase)
				.Select(static g => g.First())
				.OrderBy(static f => f.Title)
				.ToList();

			return WriteAsync("royalroad.json", distinct);
		}
	}
}