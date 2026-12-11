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
	// Single-flight badge loads, keyed by image URL. The Lazy inside each
	// entry guarantees the download factory runs exactly once per URL even
	// when many messages arrive concurrently; successful loads stay cached
	// (as a completed task) for the app's lifetime, failed loads evict
	// themselves so a later message retries.
	private static readonly ConcurrentDictionary<string, BadgeLoad> _badgeLoads;

	// Non-readonly so tests can swap in a fake-handler client via reflection
	// (this project grants no InternalsVisibleTo to the test project).
	private static HttpClient _httpClient;

	internal static ILogger? _logger;

	private Dictionary<string, string> _badges = new Dictionary<string, string>();

	private List<BadgeInfo>? _badgeImages;

	private readonly object _badgeImagesLock = new object();

	private List<(string Name, string Url)> _orderedBadges = new List<(string, string)>();

	private readonly Dictionary<string, BitmapImage> _loadedBadgeImages = new Dictionary<string, BitmapImage>();

	private int _badgeGeneration;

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
			_badges = value ?? new Dictionary<string, string>();
			RefreshBadgeImages();
		}
	}

	public List<BadgeInfo> BadgeImages
	{
		get
		{
			return _badgeImages ?? new List<BadgeInfo>();
		}
		private set
		{
			_badgeImages = value;
			this.PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("BadgeImages"));
		}
	}

	public event PropertyChangedEventHandler? PropertyChanged;

	public void InitializeBadges()
	{
		if (_badgeImages == null && _badges.Count > 0)
		{
			RefreshBadgeImages();
		}
	}

	static ChatMessage()
	{
		_badgeLoads = new ConcurrentDictionary<string, BadgeLoad>();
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
	/// Resolves badge images without ever performing network I/O on the
	/// caller thread: already-cached images publish immediately, uncached
	/// ones start (or attach to) a shared async load and publish through
	/// PropertyChanged("BadgeImages") when the download completes. A failed
	/// download simply leaves that badge out; the message stays usable.
	/// </summary>
	private void RefreshBadgeImages()
	{
		List<(string Name, string Url)> specs = ResolveBadgeSpecs(_badges);
		int generation;
		List<(string Name, BadgeLoad Load)> pending = new List<(string, BadgeLoad)>();
		lock (_badgeImagesLock)
		{
			generation = ++_badgeGeneration;
			_orderedBadges = specs;
			_loadedBadgeImages.Clear();
			foreach ((string name, string url) in specs)
			{
				BadgeLoad load = GetOrStartBadgeLoad(url);
				if (load.Image != null)
				{
					_loadedBadgeImages[name] = load.Image;
				}
				else
				{
					pending.Add((name, load));
				}
			}
		}
		PublishBadgeImages();
		foreach ((string name, BadgeLoad load) in pending)
		{
			_ = PublishWhenBadgeLoadedAsync(generation, name, load);
		}
	}

	private async Task PublishWhenBadgeLoadedAsync(int generation, string name, BadgeLoad load)
	{
		BitmapImage? image;
		try
		{
			image = await load.LazyTask.Value.ConfigureAwait(false);
		}
		catch (Exception)
		{
			return;
		}
		if (image == null)
		{
			return;
		}
		lock (_badgeImagesLock)
		{
			if (generation != _badgeGeneration)
			{
				return;
			}
			_loadedBadgeImages[name] = image;
		}
		PublishBadgeImages();
	}

	private void PublishBadgeImages()
	{
		List<BadgeInfo> snapshot;
		lock (_badgeImagesLock)
		{
			snapshot = new List<BadgeInfo>();
			foreach ((string name, string _) in _orderedBadges)
			{
				if (_loadedBadgeImages.TryGetValue(name, out BitmapImage? image))
				{
					snapshot.Add(new BadgeInfo
					{
						Name = name,
						Image = image
					});
				}
			}
		}
		BadgeImages = snapshot;
	}

	private static BadgeLoad GetOrStartBadgeLoad(string url)
	{
		BadgeLoad load = _badgeLoads.GetOrAdd(url, uri => new BadgeLoad(uri));
		_ = load.LazyTask.Value;
		return load;
	}

	private static async Task<BitmapImage?> LoadBadgeImageAsync(string url)
	{
		try
		{
			byte[] bytes;
			if (url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
			{
				// Embedded data URIs do no I/O; decode synchronously.
				string base64 = url.Substring(url.IndexOf(",") + 1);
				bytes = Convert.FromBase64String(base64);
			}
			else
			{
				bytes = await _httpClient.GetByteArrayAsync(url).ConfigureAwait(false);
			}
			return CreateFrozenBitmapImage(bytes);
		}
		catch (Exception exception)
		{
			_logger?.LogDebug(exception, "Badge image failed to load from {Uri}", url);
			return null;
		}
	}

	private static BitmapImage CreateFrozenBitmapImage(byte[] bytes)
	{
		using MemoryStream memoryStream = new MemoryStream(bytes);
		BitmapImage bitmapImage = new BitmapImage();
		bitmapImage.BeginInit();
		bitmapImage.CacheOption = BitmapCacheOption.OnLoad;
		bitmapImage.StreamSource = memoryStream;
		bitmapImage.EndInit();
		((Freezable)bitmapImage).Freeze();
		return bitmapImage;
	}

	private static List<(string Name, string Url)> ResolveBadgeSpecs(Dictionary<string, string> badges)
	{
		List<(string, string)> specs = new List<(string, string)>();
		foreach (KeyValuePair<string, string> item in badges.OrderBy<KeyValuePair<string, string>, int>((KeyValuePair<string, string> b) => GetBadgePriority(b.Key)))
		{
			string? url = null;
			string name = item.Key;
			switch (item.Key.ToLowerInvariant())
			{
			case "broadcaster":
				url = "https://static-cdn.jtvnw.net/badges/v1/5527c58c-fb7d-422d-b71b-f309dcb85cc1/1";
				name = "Broadcaster";
				break;
			case "moderator":
				url = "https://static-cdn.jtvnw.net/badges/v1/3267646d-33f0-4b17-b3df-f923a41db1d0/1";
				name = "Moderator";
				break;
			case "vip":
				url = "https://static-cdn.jtvnw.net/badges/v1/b817aba4-fad8-49e2-b88a-7cc744dfa6ec/1";
				name = "VIP";
				break;
			case "subscriber":
				url = "https://static-cdn.jtvnw.net/badges/v1/5d9f2208-5dd8-11e7-8513-2ff4adfae661/1";
				name = "Subscriber";
				break;
			case "verified":
				url = "https://static-cdn.jtvnw.net/badges/v1/d12a2e27-16f6-41d0-ab77-b780518f00a3/1";
				name = "Verified";
				break;
			}
			if (url != null)
			{
				specs.Add((name, url));
			}
			else
			{
				_logger?.LogDebug("No badge image URL mapping for badge {Badge}", item.Key);
			}
		}
		return specs;
	}

	private static int GetBadgePriority(string badgeType)
	{
		return badgeType.ToLowerInvariant() switch
		{
			"broadcaster" => 0,
			"moderator" => 1,
			"vip" => 2,
			"subscriber" => 3,
			"verified" => 4,
			_ => 99,
		};
	}

	/// <summary>One in-flight (or completed) badge download plus its published image, if any.</summary>
	private sealed class BadgeLoad
	{
		public BadgeLoad(string url)
		{
			Url = url;
			LazyTask = new Lazy<Task<BitmapImage?>>(LoadAsync, LazyThreadSafetyMode.ExecutionAndPublication);
		}

		public string Url { get; }

		public Lazy<Task<BitmapImage?>> LazyTask { get; }

		public volatile BitmapImage? Image;

		private async Task<BitmapImage?> LoadAsync()
		{
			BitmapImage? image = await LoadBadgeImageAsync(Url).ConfigureAwait(false);
			Image = image;
			if (image == null)
			{
				((ICollection<KeyValuePair<string, BadgeLoad>>)_badgeLoads).Remove(
					new KeyValuePair<string, BadgeLoad>(Url, this));
			}
			return image;
		}
	}
}
