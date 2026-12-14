using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;

namespace VyralBot.UI.ViewModels;

public class ChatMessage : INotifyPropertyChanged
{
	// Single-flight badge cache (issue #24): one Lazy<Task<...>> per URL, so
	// concurrent messages needing the same uncached badge share exactly one
	// download. The Lazy wrapper is what ConcurrentDictionary.GetOrAdd may
	// duplicate under contention; only the stored Lazy is ever forced, so
	// discarded candidates never start a request. Entries whose load failed
	// (null/faulted/canceled) are evicted and retried by the next sighting
	// itself (#116), so a later message gets a fresh load instead of the
	// badge being dead until restart.
	private static readonly ConcurrentDictionary<string, Lazy<Task<BitmapImage?>>> _badgeImageCache;

	// Completed (successful) loads by URL, for synchronous lookup when a
	// message is constructed: already-cached badges appear immediately,
	// still-pending ones publish later via PropertyChanged.
	private static readonly ConcurrentDictionary<string, BitmapImage> _completedBadgeImages;

	internal static ILogger? _logger;

	private Dictionary<string, string> _badges = new Dictionary<string, string>();

	private List<(string Name, string Url)> _desiredBadges = new List<(string Name, string Url)>();

	private List<BadgeInfo>? _badgeImages;

	private readonly object _badgeImagesLock = new object();

	private int _badgeGeneration;

	private static HttpClient _httpClient;

	/// <summary>Test seam (issue #24): lets tests install a counting/gated fake handler.</summary>
	internal static HttpClient HttpClientForTests
	{
		get => _httpClient;
		set => _httpClient = value;
	}

	/// <summary>Test seam (issue #24): clears the single-flight badge cache between tests.</summary>
	internal static void ClearBadgeImageCacheForTests()
	{
		_badgeImageCache.Clear();
		_completedBadgeImages.Clear();
	}

	public string Platform { get; set; } = "";

	public string Username { get; set; } = "";

	public string Message { get; set; } = "";

	public DateTime Timestamp { get; set; }

	/// <summary>Time for today's messages; date + time for older history.</summary>
	public string TimestampDisplay => (Timestamp.Date == DateTime.Now.Date)
		? Timestamp.ToString("h:mm tt")
		: Timestamp.ToString("MMM d, h:mm tt");

	public string Color { get; set; } = "#FFFFFF";

	public bool IsModerator { get; set; }

	public bool IsSubscriber { get; set; }

	public bool IsVip { get; set; }

	public bool IsBroadcaster { get; set; }

	public bool IsSystemMessage { get; set; } = false;

	public Dictionary<string, string> Badges
	{
		get
		{
			return _badges;
		}
		set
		{
			_badges = value;
			lock (_badgeImagesLock)
			{
				_badgeImages = null;
			}
			ComputeBadgeImages();
		}
	}

	public List<BadgeInfo> BadgeImages
	{
		get
		{
			lock (_badgeImagesLock)
			{
				return _badgeImages ?? new List<BadgeInfo>();
			}
		}
	}

	public event PropertyChangedEventHandler? PropertyChanged;

	public void InitializeBadges()
	{
		// A non-null _badgeImages only means *something* was computed — e.g.
		// the YouTube path runs the Badges setter with an empty dictionary
		// and then mutates that dictionary directly (#116). Compare the
		// desired badges against the ones the last compute used, so late
		// mutations still compute while setter-then-Initialize callers
		// (desired unchanged) remain a no-op. The mirror edge (#147): the
		// dictionary mutated to EMPTY after the setter must also recompute —
		// the empty compute clears the stale published badges and bumps the
		// generation, invalidating any still-pending load so a removed
		// badge cannot publish late. A fresh message that was never computed
		// and has nothing desired remains a no-op.
		var desired = BuildDesiredBadges();
		bool needsCompute;
		bool hadDesiredBadges;
		lock (_badgeImagesLock)
		{
			needsCompute = _badgeImages == null || !desired.SequenceEqual(_desiredBadges);
			hadDesiredBadges = _desiredBadges.Count > 0;
		}
		if (needsCompute && (_badges.Count > 0 || hadDesiredBadges))
		{
			ComputeBadgeImages();
		}
	}

	static ChatMessage()
	{
		_badgeImageCache = new ConcurrentDictionary<string, Lazy<Task<BitmapImage?>>>();
		_completedBadgeImages = new ConcurrentDictionary<string, BitmapImage>();
		_httpClient = new HttpClient
		{
			Timeout = TimeSpan.FromSeconds(5L)
		};
		_httpClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
		_httpClient.DefaultRequestHeaders.Add("Accept", "image/webp,image/apng,image/*,*/*;q=0.8");
		_httpClient.DefaultRequestHeaders.Add("Referer", "https://kick.com/");
		_httpClient.DefaultRequestHeaders.Add("Origin", "https://kick.com");
	}

	/// <summary>
	/// Gets (starting if needed) the single-flight load for a badge URL.
	/// Never blocks the caller on network I/O: the returned task completes
	/// when the download finishes, or with null if the load failed.
	/// Embedded data: URIs do no I/O and complete synchronously.
	/// </summary>
	internal static Task<BitmapImage?> LoadBadgeImageAsync(string url)
	{
		var lazy = _badgeImageCache.GetOrAdd(url, CreateBadgeLazy);
		var task = lazy.Value;
		if (IsFailedBadgeLoad(task, url))
		{
			// This sighting retries itself (#116): evict the failed entry
			// and return a fresh load's task instead of the failed one.
			// Awaiters of the old task still observe its (null) failure and
			// stay usable. Only one retry per sighting, so a load that
			// fails synchronously (e.g. a bad data: URI) cannot loop here;
			// the following sighting retries again.
			EvictBadgeLoad(url, lazy);
			var retryLazy = _badgeImageCache.GetOrAdd(url, CreateBadgeLazy);
			return retryLazy.Value;
		}
		return task;
	}

	private static Lazy<Task<BitmapImage?>> CreateBadgeLazy(string url)
	{
		return new Lazy<Task<BitmapImage?>>(
			() => DownloadBadgeImageAsync(url),
			LazyThreadSafetyMode.ExecutionAndPublication);
	}

	private static bool IsFailedBadgeLoad(Task<BitmapImage?> task, string url)
	{
		// A successful load stores its image in _completedBadgeImages before
		// completing, so completed-but-absent means failed/faulted/canceled.
		return task.IsCompleted && !_completedBadgeImages.ContainsKey(url);
	}

	private static void EvictBadgeLoad(string url, Lazy<Task<BitmapImage?>> lazy)
	{
		// Conditional remove: only evicts if this exact Lazy is still cached.
		((ICollection<KeyValuePair<string, Lazy<Task<BitmapImage?>>>>)_badgeImageCache)
			.Remove(new KeyValuePair<string, Lazy<Task<BitmapImage?>>>(url, lazy));
	}

	private static async Task<BitmapImage?> DownloadBadgeImageAsync(string url)
	{
		try
		{
			byte[] array;
			if (url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
			{
				int commaIndex = url.IndexOf(",");
				if (commaIndex < 0)
				{
					return null;
				}
				array = Convert.FromBase64String(url.Substring(commaIndex + 1));
			}
			else
			{
				array = await _httpClient.GetByteArrayAsync(url).ConfigureAwait(false);
			}
			var bitmapImage = CreateBadgeBitmap(array);
			if (bitmapImage != null)
			{
				_completedBadgeImages[url] = bitmapImage;
			}
			return bitmapImage;
		}
		catch (Exception exception)
		{
			_logger?.LogWarning(exception, "[LoadBadgeImage] Failed to load badge from {Uri}", url);
			return null;
		}
	}

	private static BitmapImage? CreateBadgeBitmap(byte[] bytes)
	{
		try
		{
			using (MemoryStream memoryStream = new MemoryStream(bytes))
			{
				BitmapImage bitmapImage = new BitmapImage();
				bitmapImage.BeginInit();
				bitmapImage.CacheOption = BitmapCacheOption.OnLoad;
				bitmapImage.StreamSource = memoryStream;
				bitmapImage.EndInit();
				((Freezable)bitmapImage).Freeze();
				return bitmapImage;
			}
		}
		catch (Exception exception)
		{
			_logger?.LogWarning(exception, "[LoadBadgeImage] Failed to decode badge image ({Size} bytes)", bytes.Length);
			return null;
		}
	}

	private static bool TryGetCachedBadgeImage(string url, out BitmapImage? image)
	{
		return _completedBadgeImages.TryGetValue(url, out image);
	}

	// Caller must hold _badgeImagesLock. Each desired URL is checked exactly
	// once in this pass: cached URLs go into the result, the rest are
	// appended to pendingUrls (when given) — the caller attaches loads for
	// precisely that pending set, captured atomically with this snapshot
	// (#116 lost-publish window).
	private List<BadgeInfo> BuildAvailableBadgeImages(List<string>? pendingUrls = null)
	{
		var list = new List<BadgeInfo>();
		foreach (var (name, url) in _desiredBadges)
		{
			if (TryGetCachedBadgeImage(url, out var bitmapImage) && bitmapImage != null)
			{
				list.Add(new BadgeInfo
				{
					Name = name,
					Image = bitmapImage
				});
			}
			else
			{
				pendingUrls?.Add(url);
			}
		}
		return list;
	}

	private void PublishBadgeImages(int generation)
	{
		lock (_badgeImagesLock)
		{
			if (generation != _badgeGeneration)
			{
				return;
			}
			_badgeImages = BuildAvailableBadgeImages();
		}
		this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("BadgeImages"));
	}

	// Fire-and-forget (async void): never throws, so a failed/slow badge
	// download can never break message construction — the message simply
	// keeps its remaining badges.
	private async void AttachBadgeLoadAsync(int generation, string url, SynchronizationContext? syncContext)
	{
		try
		{
			var image = await LoadBadgeImageAsync(url).ConfigureAwait(false);
			if (image == null)
			{
				return;
			}
			if (syncContext != null)
			{
				syncContext.Post(_ =>
				{
					try
					{
						PublishBadgeImages(generation);
					}
					catch (Exception exception)
					{
						_logger?.LogError(exception, "[BadgeLoad] Failed to publish badge images");
					}
				}, null);
			}
			else
			{
				PublishBadgeImages(generation);
			}
		}
		catch (Exception exception)
		{
			_logger?.LogError(exception, "[BadgeLoad] Failed to publish badge images for {Uri}", url);
		}
	}

	private List<(string Name, string Url)> BuildDesiredBadges()
	{
		var desired = new List<(string Name, string Url)>();
		foreach (KeyValuePair<string, string> item in _badges.OrderBy<KeyValuePair<string, string>, int>((KeyValuePair<string, string> b) => GetBadgePriority(b.Key)))
		{
			string? text = null;
			string name = item.Key;
			switch (item.Key.ToLowerInvariant())
			{
			case "broadcaster":
				text = "https://static-cdn.jtvnw.net/badges/v1/5527c58c-fb7d-422d-b71b-f309dcb85cc1/1";
				name = "Broadcaster";
				break;
			case "moderator":
				text = "https://static-cdn.jtvnw.net/badges/v1/3267646d-33f0-4b17-b3df-f923a41db1d0/1";
				name = "Moderator";
				break;
			case "vip":
				text = "https://static-cdn.jtvnw.net/badges/v1/b817aba4-fad8-49e2-b88a-7cc744dfa6ec/1";
				name = "VIP";
				break;
			case "subscriber":
				text = "https://static-cdn.jtvnw.net/badges/v1/5d9f2208-5dd8-11e7-8513-2ff4adfae661/1";
				name = "Subscriber";
				break;
			case "verified":
				text = "https://static-cdn.jtvnw.net/badges/v1/d12a2e27-16f6-41d0-ab77-b780518f00a3/1";
				name = "Verified";
				break;
			}
			if (text != null)
			{
				desired.Add((name, text));
			}
		}

		return desired;
	}

	private List<BadgeInfo> ComputeBadgeImages()
	{
		var desired = BuildDesiredBadges();

		List<BadgeInfo> available;
		List<string> pendingUrls;
		int generation;
		lock (_badgeImagesLock)
		{
			generation = ++_badgeGeneration;
			_desiredBadges = desired;
			pendingUrls = new List<string>();
			available = BuildAvailableBadgeImages(pendingUrls);
			_badgeImages = available;
		}
		this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("BadgeImages"));

		// Already-cached badges are in the list above; badges pending at
		// snapshot time load in the background (single-flight per URL) and
		// publish via PropertyChanged("BadgeImages") on completion. The
		// caller thread never waits on the network. Attach exactly the
		// pending set captured under the lock above — do NOT re-check the
		// cache here: a download completing between the snapshot and this
		// loop must still attach (its already-completed task publishes a
		// rebuilt list that now includes it), otherwise that message would
		// permanently lack the badge (#116 lost-publish window).
		SynchronizationContext? syncContext = SynchronizationContext.Current;
		foreach (var url in pendingUrls)
		{
			AttachBadgeLoadAsync(generation, url, syncContext);
		}
		return available;
	}

	private static int GetBadgePriority(string badgeType)
	{
		string text = badgeType.ToLowerInvariant();
		if (1 == 0)
		{
		}
		int result = text switch
		{
			"broadcaster" => 0,
			"moderator" => 1,
			"vip" => 2,
			"subscriber" => 3,
			"verified" => 4,
			_ => 99,
		};
		if (1 == 0)
		{
		}
		return result;
	}
}
