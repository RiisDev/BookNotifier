using BookNotifier.Services;
using BookNotifier.Integrations.GoodReads;
using BookNotifier.Integrations.ScribbleHub;

namespace BookNotifier.Utilities
{	internal static class SelfCheck
	{
		public static void Run()
		{
			DateTime now = DateTime.UtcNow;

			Assert(ScribbleClient.ParseScribbleDate("6 mins ago") is { } relMins && Math.Abs((now - relMins).TotalMinutes - 6) < 1,
				"ScribbleHub relative 'mins ago' date");

			Assert(ScribbleClient.ParseScribbleDate("2 days ago") is { } relDays && Math.Abs((now - relDays).TotalDays - 2) < 0.01,
				"ScribbleHub relative 'days ago' date");

			Assert(ScribbleClient.ParseScribbleDate("Sep 19, 2026 04:51 AM") is { Year: 2026, Month: 9, Day: 19 },
				"ScribbleHub absolute date");

			Assert(ScribbleClient.ParseScribbleDate("not a date") is null,
				"ScribbleHub unparseable date returns null");

			Assert(GoodReadsClient.ParsePublicationInfo("First published July 6, 2021") is { Year: 2021, Month: 7, Day: 6 },
				"GoodReads publication info with day");

			Assert(GoodReadsClient.ParsePublicationInfo(null) is null,
				"GoodReads null publication info returns null");

			GoodReadsKnownBook gr1 = new() { Title = "The Only Sorcerer", AuthorName = "A", Url = "https://www.goodreads.com/book/show/244814976-the-only-sorcerer" };
			GoodReadsKnownBook gr2 = gr1 with { Title = "The Only Sorcerer (Mage Academy Book 1)", Url = "https://www.goodreads.com/book/show/244814976" };
			Assert(FileStoreService.CreateGoodReadsKey(gr1) == FileStoreService.CreateGoodReadsKey(gr2),
				"GoodReads key survives title/slug changes");

			Assert(GoodReadsClient.StripSeriesPosition("DESTINY;DIVINE #1") == "DESTINY;DIVINE"
				&& GoodReadsClient.StripSeriesPosition("The Grand Imperial Prince #2.5") == "The Grand Imperial Prince"
				&& GoodReadsClient.StripSeriesPosition("Series #1 Remix") == "Series #1 Remix",
				"GoodReads series name drops trailing position only");

			Log("[selftest] All checks passed.");
		}

		private static void Assert(bool condition, string what)
		{
			if (!condition) throw new InvalidOperationException($"[selftest] FAILED: {what}");
		}
	}
}
