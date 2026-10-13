using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using BookNotifier.Services;
using LiteroticaApi.Api;
using LiteroticaApi.AuthClientData;
using LiteroticaApi.AuthClientData.DataObjects;
using LiteroticaApi.DataObjects;
using Activity = LiteroticaApi.AuthClientData.DataObjects.Activity;

namespace BookNotifier.Integrations.Literotica
{
	internal class LiteroticaClient : IDisposable
	{
		public static string ComputeMd5Hash(string input)
		{
			byte[] inputBytes = Encoding.UTF8.GetBytes(input);
			byte[] hashBytes = MD5.HashData(inputBytes);
			StringBuilder sb = new();
			foreach (byte b in hashBytes) sb.Append(b.ToString("x2"));
			return sb.ToString();
		}

		// A full catalog crawl is expensive (one throttled call per author), so it only happens on first run, for newly
		// favourited authors, and for authors the followed-authors activity feed shows an unseen chapter for.
		private const int ActivityWindow = 20;

		// Activity entries already acted on this process, so one the catalog never resolves doesn't re-trigger a refresh
		// every cycle. The client is recreated each cycle, hence static.
		private static readonly HashSet<string> HandledActivityUrls = new(StringComparer.OrdinalIgnoreCase);

		private readonly AuthClient _authClient = new();
		private readonly string _username;
		private readonly string _password;

		public LiteroticaClient(string username, string password)
		{
			_username = username;
			_password = password;

			string? versionData = typeof(Program).Assembly
				.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
				?.InformationalVersion;

			Log($"[literotica] LiteroticaSdk Version: {ComputeMd5Hash(versionData ?? "")}");
		}

		public void Dispose()
		{
			GC.SuppressFinalize(this);
			(_authClient as IDisposable)?.Dispose();
		}

		// Called once per cycle by RunLoopAsync in Program.cs
		public async Task RunAsync()
		{
			Log($"[literotica] Logging into {_username}...");
			bool loggedIn = await _authClient.LoginAsync(_username, _password);

			if (!loggedIn)
				throw new InvalidOperationException("Failed to log in to Literotica.");

			await RunWatcher();
		}

		private async Task RunWatcher()
		{
			Log("[literotica] Running watcher...");

			IReadOnlyList<Author> favoriteAuthors = await GetAllFavoriteAuthorsAsync();
			Log($"[literotica] Found {favoriteAuthors.Count} favourited author(s).");

			if (favoriteAuthors.Count <= 0)
			{
				Log("[literotica] Failed to retrieve favourite authors, skipping watcher run.");
				return;
			}

			HashSet<string> currentAuthorUsernames = favoriteAuthors
				.Select(static a => a.Username.ToString())
				.Where(static u => !string.IsNullOrWhiteSpace(u))
				.ToHashSet(StringComparer.OrdinalIgnoreCase);

			LiteroticaKnownData known = await FileStoreService.LoadLiteroticaAsync();
			bool isFirstRun = known.Works.Count == 0 && known.Authors.Count == 0;
			Log($"[literotica] Cached: {known.Works.Count} work(s) across {known.Authors.Count} author(s). IsFirstRun: {isFirstRun}");

			// Chapters are matched by URL (/s/<id>) across ALL of an author's cached works, never via the work's
			// title: titles change on rename, and the same chapter can be listed under two series of one author.
			Dictionary<string, LiteroticaKnownChapter> knownChaptersByUrl = known.Works
				.SelectMany(static w => w.Chapters)
				.DistinctBy(static c => c.Url, StringComparer.OrdinalIgnoreCase)
				.ToDictionary(static c => c.Url, StringComparer.OrdinalIgnoreCase);
			HashSet<string> seenChapterUrls = new(StringComparer.OrdinalIgnoreCase);

			string[] newAuthorUsernames = [.. currentAuthorUsernames.Except(known.Authors, StringComparer.OrdinalIgnoreCase)];
			Log($"[literotica] {newAuthorUsernames.Length} newly favourited author(s) to check.");

			foreach (string newAuthorUsername in newAuthorUsernames)
			{
				await Task.Delay(Random.Shared.Next(1000, 3001));

				Author? author = await AuthorsApi.GetAuthorByUsernameAsync(newAuthorUsername);
				if (author is null)
				{
					Log($"[literotica] Failed to retrieve author data for {newAuthorUsername}, skipping.");
					continue;
				}

				if (isFirstRun) continue;

				Log($"[literotica] New author favourited: {newAuthorUsername}");
				await NotificationService.SendNewLitAuthorAsync(
					newAuthorUsername,
					$"https://www.literotica.com/authors/{newAuthorUsername}",
					author.StoriesCount ?? 0);
			}

			HashSet<string> authorsToFetch = await FindAuthorsToFetchAsync(currentAuthorUsernames, newAuthorUsernames, known, knownChaptersByUrl, isFirstRun);
			Log($"[literotica] Refreshing {authorsToFetch.Count}/{currentAuthorUsernames.Count} author(s).");

			List<LiteroticaKnownWork> updatedWorks = [];
			HashSet<string> fetchedAuthors = new(StringComparer.OrdinalIgnoreCase);
			int newChapterCount = 0;
			int authorIndex = 0;
			Stopwatch stopwatch = Stopwatch.StartNew();

			foreach (string authorUsername in authorsToFetch)
			{
				authorIndex++;
				Log($"[literotica] [{authorIndex}/{authorsToFetch.Count}] Fetching works for {authorUsername}...");

				await Task.Delay(Random.Shared.Next(1000, 3001));

				IReadOnlyList<StoryDatum> works;
				try
				{
					works = await AuthorsApi.GetAllWorksAsync(authorUsername);
				}
				catch (Exception ex)
				{
					LogError($"[literotica] Failed to retrieve works for {authorUsername}, skipping. {ex.Message}");
					continue;
				}

				fetchedAuthors.Add(authorUsername);
				bool isNewAuthor = newAuthorUsernames.Contains(authorUsername, StringComparer.OrdinalIgnoreCase);
				Log($"[literotica] [{authorIndex}/{authorsToFetch.Count}] {authorUsername} has {works.Count} work(s).");

				if (authorIndex == 1)
				{
					TimeSpan estimated = stopwatch.Elapsed * authorsToFetch.Count;
					Log($"[literotica] First author took {stopwatch.Elapsed.TotalSeconds:F1}s, estimated total: {estimated:mm\\:ss}");
				}

				foreach (StoryDatum work in works)
				{
					// A series has one chapter per part; a standalone story is a single chapter of itself.
					IEnumerable<(string Title, long? Id, string Url, string DateApprove)> parts = work.Parts is { Count: > 0 }
						? work.Parts.Select(static p => (p.Title, p.Id, p.Url, p.DateApprove))
						: [(work.Title, work.Id, work.Url, work.DateApprove)];

					List<LiteroticaKnownChapter> chapters = [];
					foreach ((string title, long? id, string url, string dateApprove) in parts)
					{
						string chapterUrl = $"https://www.literotica.com/s/{(id is null ? url : id)}";

						if (knownChaptersByUrl.TryGetValue(chapterUrl, out LiteroticaKnownChapter? existingChapter))
						{
							chapters.Add(existingChapter);
							continue;
						}

						DateTime publishedAt = DateTime.TryParseExact(dateApprove, "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed)
							? parsed
							: DateTime.UtcNow;

						LiteroticaKnownChapter newChapter = new(title, chapterUrl, publishedAt);
						chapters.Add(newChapter);

						// Already announced under another series of the same author this cycle.
						if (!seenChapterUrls.Add(chapterUrl)) continue;
						newChapterCount++;

						// A newly favourited author is announced once above; their back catalog is saved silently.
						if (isFirstRun || isNewAuthor) continue;

						Log($"[literotica] New story found: {title} by {authorUsername}");
						await NotificationService.SendNewLitStoryAsync(authorUsername, title, chapterUrl);
					}

					updatedWorks.Add(new LiteroticaKnownWork(work.Title, work.Url, authorUsername, chapters));
				}
			}

			// Carry over works for authors that failed to fetch or were unfollowed this cycle. Keyed by author, not
			// work title, so a renamed work is replaced instead of lingering as a stale duplicate.
			LiteroticaKnownWork[] carriedOverWorks = [.. known.Works.Where(w => !fetchedAuthors.Contains(w.Author))];
			if (carriedOverWorks.Length > 0)
				Log($"[literotica] Carrying over {carriedOverWorks.Length} cached work(s) not touched this cycle.");
			updatedWorks.AddRange(carriedOverWorks);

			// "hiatus" per author = no chapter published in the last month.
			DateTime staleThreshold = DateTime.UtcNow.AddDays(-30);
			Dictionary<string, DateTime> latestByAuthor = updatedWorks
				.GroupBy(static w => w.Author, StringComparer.OrdinalIgnoreCase)
				.ToDictionary(static g => g.Key, static g => g.Max(w => w.Chapters.Max(c => c.PublishedAt)), StringComparer.OrdinalIgnoreCase);

			updatedWorks = updatedWorks
				.Select(w => w with
				{
					Status = latestByAuthor.TryGetValue(w.Author, out DateTime latest) && latest >= staleThreshold
						? "ongoing"
						: "hiatus"
				})
				.ToList();

			await FileStoreService.SaveLiteroticaAsync(new LiteroticaKnownData
			{
				Authors = currentAuthorUsernames,
				Works = updatedWorks
			});

			Log($"[literotica] Successfully ran watcher! {newChapterCount} new chapter(s), {updatedWorks.Count} total work(s) saved.");
		}

		private async Task<HashSet<string>> FindAuthorsToFetchAsync(
			HashSet<string> currentAuthors,
			string[] newAuthors,
			LiteroticaKnownData known,
			Dictionary<string, LiteroticaKnownChapter> knownChaptersByUrl,
			bool isFirstRun)
		{
			if (isFirstRun) return currentAuthors;

			// New authors need their whole catalog; so do authors whose earlier fetch never produced any works.
			HashSet<string> cachedAuthors = known.Works.Select(static w => w.Author).ToHashSet(StringComparer.OrdinalIgnoreCase);
			HashSet<string> toFetch = new(newAuthors.Concat(currentAuthors.Where(a => !cachedAuthors.Contains(a))), StringComparer.OrdinalIgnoreCase);

			Activity? activity = await _authClient.Activity.GetFollowedAuthorsActivityAsync(ActivityWindow);
			if (activity is null || activity.Data.Count == 0)
			{
				LogError("[literotica] Failed to retrieve followed-authors activity, only refreshing new authors this cycle.");
				return toFetch;
			}

			List<(string Author, string Url, string? Title)> unseen = [];
			foreach (ActivityData entry in activity.Data.Where(static e => e.Action == "published-story"))
			{
				Story? story = entry.What?.Story;
				if (story is null) continue;

				string url = $"https://www.literotica.com/s/{(story.Id is null ? story.Url : story.Id)}";
				string author = entry.Who.Username.ToString();

				if (knownChaptersByUrl.ContainsKey(url) || HandledActivityUrls.Contains(url)) continue;
				if (!currentAuthors.Contains(author)) continue;

				unseen.Add((author, url, story.Title));
			}

			foreach ((string author, string url, string? title) in unseen)
			{
				Log($"[literotica] Unseen activity: '{title}' by {author}.");
				toFetch.Add(author);
				HandledActivityUrls.Add(url);
			}

			// Every entry in a full window unseen means the window may not reach back to the last run: resync everyone.
			if (activity.Data.Count >= ActivityWindow && unseen.Count >= activity.Data.Count)
			{
				Log("[literotica] Activity window is entirely unseen, falling back to a full refresh.");
				return currentAuthors;
			}

			return toFetch;
		}

		private async Task<IReadOnlyList<Author>> GetAllFavoriteAuthorsAsync()
		{
			List<Author> authors = [];

			FavouriteAuthor? page = await UsersApi.GetFavoriteAuthorsAsync(_username, 1, 200);
			if (page?.Data is null)
			{
				Log("[literotica] Favourite authors page 1 returned no data.");
				return authors;
			}

			authors.AddRange(page.Data);
			Log($"[literotica] Favourite authors page 1/{page.LastPage ?? 1} ({page.Data.Count} author(s)).");

			for (int pageNumber = 2; pageNumber <= (page.LastPage ?? 1); pageNumber++)
			{
				FavouriteAuthor? nextPage = await UsersApi.GetFavoriteAuthorsAsync(_username, pageNumber, 200);
				if (nextPage?.Data != null)
				{
					authors.AddRange(nextPage.Data);
					Log($"[literotica] Favourite authors page {pageNumber}/{page.LastPage ?? 1} ({nextPage.Data.Count} author(s)).");
				}
			}

			return authors;
		}
	}
}