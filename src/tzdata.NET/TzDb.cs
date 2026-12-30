using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace tzdata
{
    public class TzDbOptions
    {
        /// <summary>Where the downloaded files are stored. Defaults to LocalApplicationData/tzdata.NET.</summary>
        public string CacheDirectory { get; set; }
        /// <summary>Source files to download and parse. Defaults to <see cref="TzDownloader.DefaultFiles"/>.</summary>
        public IList<string> Files { get; set; }
        /// <summary>When true, zones from backzone replace links of the same name.</summary>
        public bool IncludeBackzone { get; set; }
        /// <summary>How long a cached copy is trusted before checking for a newer version.</summary>
        public TimeSpan CheckInterval { get; set; } = TimeSpan.FromDays(1);
        public HttpClient HttpClient { get; set; }
    }

    public class TzDb
    {
        private readonly TzData _data;
        private readonly TzDownloader _downloader;

        private TzDb(TzData data, string version, TzDownloader downloader)
        {
            _data = data;
            Version = version;
            _downloader = downloader;
        }

        /// <summary>The tz release version of the loaded data (e.g. "2025b").</summary>
        public string Version { get; }

        /// <summary>
        /// Loads the database, downloading it if missing, outdated, or when forced.
        /// </summary>
        /// <remarks>Uses the cached database when it is complete and current. Offline update checks leave
        /// the cached database available.</remarks>
        /// <param name="options">The options controlling the cache location, files, download HTTP client, update interval, and backzone data.</param>
        /// <param name="forceDownload">Whether to download the latest database even if a complete cached copy is available.</param>
        /// <param name="ct">The cancellation token used to cancel download operations.</param>
        /// <returns>A task that represents the asynchronous load operation and contains the loaded time zone database.</returns>
        public static async Task<TzDb> LoadAsync(TzDbOptions options = null, bool forceDownload = false, CancellationToken ct = default(CancellationToken))
        {
            options = options ?? new TzDbOptions();
            string dir = options.CacheDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "tzdata.NET");
            var files = options.Files ?? TzDownloader.DefaultFiles;
            var downloader = new TzDownloader(options.HttpClient);

            string local = TzDownloader.ReadLocalVersion(dir);
            bool complete = local != null && files.All(f => File.Exists(Path.Combine(dir, f)));
            string versionFile = Path.Combine(dir, TzDownloader.VersionFileName);

            if (!complete || forceDownload)
            {
                string latest = await downloader.GetLatestVersionAsync(ct).ConfigureAwait(false);
                await downloader.DownloadAsync(dir, latest, files, ct).ConfigureAwait(false);
            }
            else if (DateTime.UtcNow - File.GetLastWriteTimeUtc(versionFile) > options.CheckInterval)
            {
                try
                {
                    string latest = await downloader.GetLatestVersionAsync(ct).ConfigureAwait(false);
                    if (!string.Equals(latest, local, StringComparison.Ordinal))
                        await downloader.DownloadAsync(dir, latest, files, ct).ConfigureAwait(false);
                    else
                        File.SetLastWriteTimeUtc(versionFile, DateTime.UtcNow);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // offline: keep using the cached copy
                }
            }

            var db = FromDirectory(dir, files, options.IncludeBackzone);

            return new TzDb(db._data, db.Version, downloader);
        }

        /// <summary>
        /// Loads from an already populated directory without any network access.
        /// </summary>
        /// <param name="directory">The directory containing the time zone data files.</param>
        /// <param name="files">The list of files to load. If null, the default files are used.</param>
        /// <param name="includeBackzone">Whether to include backzone data.</param>
        /// <returns>The loaded time zone database.</returns>
        public static TzDb FromDirectory(string directory, IEnumerable<string> files = null, bool includeBackzone = false)
        {
            var data = new TzData();
            var list = (files ?? TzDownloader.DefaultFiles).ToList();

            foreach (var f in list.Where(f => f != "backzone"))
                TzParser.ParseInto(data, File.ReadAllText(Path.Combine(directory, f)));

            string bz = Path.Combine(directory, "backzone");
            if (includeBackzone && list.Contains("backzone") && File.Exists(bz))
            {
                var back = new TzData();
                TzParser.ParseInto(back, File.ReadAllText(bz));

                foreach (var z in back.Zones)
                {
                    data.Zones[z.Key] = z.Value;
                    data.Links.Remove(z.Key);
                }

                foreach (var r in back.Rules)
                    if (!data.Rules.ContainsKey(r.Key)) data.Rules[r.Key] = r.Value;
            }
            return new TzDb(data, TzDownloader.ReadLocalVersion(directory), null);
        }

        /// <summary>Checks whether the database is up to date with the latest release.</summary>
        /// <param name="ct">The cancellation token used to cancel the operation.</param>
        /// <returns>A task that represents the asynchronous check operation and contains a boolean indicating whether the database is up to date.</returns>
        public async Task<bool> IsUpToDateAsync(CancellationToken ct = default)
        {
            return string.Equals(await GetLatestVersionAsync(ct).ConfigureAwait(false), Version, StringComparison.Ordinal);
        }

        /// <summary>Gets the latest version string from the upstream source.</summary>
        /// <param name="ct">The cancellation token used to cancel the operation.</param>
        /// <returns>A task that represents the asynchronous operation and contains the latest version string.</returns>
        public Task<string> GetLatestVersionAsync(CancellationToken ct = default)
        {
            return (_downloader ?? new TzDownloader()).GetLatestVersionAsync(ct);
        }

        /// <summary>Raw parsed data.</summary>
        public TzData Data { get { return _data; } }

        public IEnumerable<string> CanonicalIds { get { return _data.Zones.Keys; } }
        
        /// <summary>Checks whether the specified time zone identifier is known.</summary>
        /// <param name="id">The time zone identifier to check.</param>
        /// <returns>True if the identifier is known; otherwise, false.</returns>
        public bool IsKnown(string id)
        {
            return _data.Zones.ContainsKey(id) || _data.Links.ContainsKey(id);
        }

        /// <summary>Returns the canonical zone for an alias (or the id itself if already canonical).</summary>
        public string GetCanonicalId(string id)
        {
            if (!IsKnown(id))
                throw new ArgumentException("Unknown time zone: " + id, nameof(id));
            
            return TzResolver.Canonical(_data, id);
        }

        /// <summary>Returns all aliases that resolve to the given canonical zone.</summary>
        public IReadOnlyList<string> GetAliases(string canonicalId)
        {
            string canon = GetCanonicalId(canonicalId);

            return _data.Links.Keys
                .Where(k => !_data.Zones.ContainsKey(k) && string.Equals(TzResolver.Canonical(_data, k), canon, StringComparison.OrdinalIgnoreCase))
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>
        /// Builds a <see cref="TimeZoneInfo"/> carrying the zone's historical offsets, using
        /// <see cref="TimeZoneInfo.CreateCustomTimeZone(string, TimeSpan, string, string, string, TimeZoneInfo.AdjustmentRule[])"/>.
        /// History is limited to 2006 and later; earlier dates use the offset in effect at the start of 2006.
        /// </summary>
        /// <param name="id">A zone or alias.</param>
        /// <param name="throughYear">Last year for which rules are generated (default: ten years from now). Rules that repeat
        /// forever end in one open-ended rule. Repeating rules that cannot be expressed that way keep their base offset
        /// after that year.</param>
        public TimeZoneInfo ToTimeZoneInfo(string id, int? throughYear = null)
        {
            if (!IsKnown(id))
                throw new ArgumentException("Unknown time zone: " + id, nameof(id));
            
            return TzTimeZoneConverter.Convert(_data, id, throughYear ?? DateTime.UtcNow.Year + 10);
        }

        /// <summary>Gets the rule (offset, abbreviation, boundaries) in effect for a zone at an instant.</summary>
        /// <param name="id">The time zone identifier.</param>
        /// <param name="instant">The instant for which to get the rule.</param>
        /// <returns>The rule information in effect at the specified instant.</returns>
        public TzRuleInfo GetRule(string id, DateTimeOffset instant)
        {
            return TzResolver.Resolve(_data, id, instant.UtcDateTime);
        }
    }
}
