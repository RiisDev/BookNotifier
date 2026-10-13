using System.Net;
using System.Runtime.CompilerServices;

namespace BookNotifier.Utilities
{
	internal static class HttpRetry
	{
		public static async Task<(string Content, HttpStatusCode StatusCode)> GetWithRetryAsync(HttpClient client, string url, int maxRetries = 5, CancellationToken cancellationToken = default, [CallerFilePath] string callerFile = "", [CallerMemberName] string caller = "")
		{
			string sender = $"[{Path.GetFileNameWithoutExtension(callerFile)}.{caller}]";

			for (int attempt = 1; ; attempt++)
			{
				try
				{
					using HttpResponseMessage response = await client.GetAsync(url, cancellationToken);

					// A WAF challenge (202 + x-amzn-waf-action) won't clear by waiting; return it so the caller can fall back.
					if (response.StatusCode is HttpStatusCode.ServiceUnavailable or (HttpStatusCode)429 && attempt < maxRetries)
					{
						TimeSpan delay = TimeSpan.FromSeconds(Math.Pow(2, attempt));
						LogError($"{sender} Retry {attempt}/{maxRetries} for {url} due to {(int)response.StatusCode}. Waiting {delay.TotalSeconds}s");
						await Task.Delay(delay, cancellationToken);
						continue;
					}

					return (await response.Content.ReadAsStringAsync(cancellationToken), response.StatusCode);
				}
				catch (HttpRequestException ex) when (attempt < maxRetries)
				{
					TimeSpan delay = TimeSpan.FromSeconds(Math.Pow(2, attempt));
					LogError($"{sender} Retry {attempt}/{maxRetries} for {url} due to {ex.Message}. Waiting {delay.TotalSeconds}s");
					await Task.Delay(delay, cancellationToken);
				}
				catch (TaskCanceledException) when (attempt < maxRetries)
				{
					TimeSpan delay = TimeSpan.FromSeconds(Math.Pow(2, attempt));
					LogError($"{sender} Retry {attempt}/{maxRetries} for {url} due to timeout. Waiting {delay.TotalSeconds}s");
					await Task.Delay(delay, cancellationToken);
				}
			}
		}

		public static bool IsSuccess(HttpStatusCode statusCode) => (int)statusCode is >= 200 and < 300;
	}
}
