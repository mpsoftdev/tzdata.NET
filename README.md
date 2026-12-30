# tzdata.NET   [![NuGet Version](https://img.shields.io/nuget/v/tzdata.NET.svg?style=flat)](https://www.nuget.org/packages/tzdata.NET)

A lightweight .NET library that downloads, parses and queries the IANA Time Zone Database (tzdata) source files from [eggert/tz](https://github.com/eggert/tz).

It is meant as a **companion** to libraries such as TimeZoneConverter, not a replacement. Its main feature is that the data can be updated at runtime, without waiting for a new library release.

Targets: .NET Standard 2.0, .NET Framework 4.7, .NET 10, .NET 11.

## Features

- **Downloader**: fetches the tz source files when missing, outdated, or on explicit request.
- **Version checker**: compares the local release with the latest upstream release.
- **Parser**: reads `Rule`, `Zone` and `Link` lines from `africa`, `antarctica`, `asia`, `australasia`, `backward`, `backzone`, `etcetera`, `europe`, `factory`, `northamerica`, `southamerica` (or any other file list you provide).
- **Canonical resolver**: finds the canonical zone of an alias.
- **Alias resolver**: lists the aliases of a canonical zone.
- **Rule provider**: returns the rule in effect for a zone at a given instant (offsets, abbreviation, validity boundaries, rule name and letter).
- **TimeZoneInfo conversion**: `db.ToTimeZoneInfo(id)` builds a `TimeZoneInfo` with the zone's offsets from 2006 on (see limitations).

## Usage

```csharp
using tzdata;

// Loads from the cache, downloading when missing or older than the latest release.
TzDb db = await TzDb.LoadAsync();

Console.WriteLine(db.Version);                        // e.g. "2025b"

// Aliases and canonical names
string canonical = db.GetCanonicalId("US/Eastern");   // "America/New_York"
var aliases = db.GetAliases("America/New_York");      // e.g. "US/Eastern", ...

// Rule in effect at an instant
TzRuleInfo rule = db.GetRule("America/New_York", DateTimeOffset.UtcNow);
Console.WriteLine(rule.Abbreviation);                 // "EST" / "EDT"
Console.WriteLine(rule.TotalOffset);                  // -05:00:00 / -04:00:00
Console.WriteLine(rule.IsDaylightSaving);
Console.WriteLine(rule.ValidFrom);                    // start of this period (null if unbounded)
Console.WriteLine(rule.ValidUntil);                   // next transition / "until" boundary (null if unbounded)
```

### Options

```csharp
var db = await TzDb.LoadAsync(new TzDbOptions
{
    CacheDirectory  = @"C:\data\tz",              // default: LocalApplicationData/tzdata.NET
    Files           = new[] { "africa", "asia" }, // default: TzDownloader.DefaultFiles
    IncludeBackzone = true,                       // backzone zones replace links of the same name
    CheckInterval   = TimeSpan.FromDays(7),       // default: 1 day
    HttpClient      = myHttpClient                // optional
});

// Force a fresh download
var fresh = await TzDb.LoadAsync(forceDownload: true);
```

Loading behavior:

1. Cache missing or incomplete: downloads the latest release.
2. Cache older than `CheckInterval`: checks the latest version and downloads only if it differs. If offline, the cached data is used.
3. Otherwise: uses the cache with no network access.

### Version checking

```csharp
string latest = await db.GetLatestVersionAsync();
bool upToDate = await db.IsUpToDateAsync();
```

### Offline use

```csharp
var db = TzDb.FromDirectory(@"C:\data\tz");
```

### Lower-level components

- `TzDownloader`: `GetLatestVersionAsync`, `DownloadAsync`, `ReadLocalVersion`.
- `TzParser`: `Parse`, `ParseInto`.
- `TzDb.Data`: the parsed `TzData` (`Rules`, `Zones`, `Links`).

## Notes and limitations

- Rule resolution evaluates transitions from the tz source rules; it is not a full re-implementation of `zic` and has not been validated against every zone in the database.
- `TzRuleInfo.ValidFrom`/`ValidUntil` reflect the nearest transition or zone-line boundary.
- Unknown zone IDs throw `ArgumentException`.

### `ToTimeZoneInfo`

`ToTimeZoneInfo` builds a `TimeZoneInfo` from adjustment rules, which cannot express everything tzdata can. How it is built depends on the runtime:

- **.NET 11**: one UTC-dated rule per offset change, followed by one open-ended rule with floating transitions for rules that repeat forever. The public API cannot create UTC-dated rules, so the zone is built with `TimeZoneInfo.FromSerializedString`. That relies on the runtime's serialization format, so the result is checked against the zone's transitions; when the check fails, the zone falls back to one rule per calendar year (still followed by the floating rule when possible).
- **.NET 10, .NET Framework 4.7, and the .NET Standard 2.0 build** (used on other runtimes, such as .NET 8): one rule per standard-time day for each offset change, constant rules for the stretches between changes, and the same open-ended floating rule. Earlier standard offsets are kept in the rules' `BaseUtcOffsetDelta`. .NET 10 sets it through the public API; the .NET Framework and .NET Standard builds use `TimeZoneInfo.FromSerializedString`, after checking once that the runtime applies it.

`BaseUtcOffset` is the zone's latest standard offset. `Id`, `DisplayName`, `StandardName` and `DaylightName` are all the zone ID as given: there are no abbreviations or localized names. `Etc/UTC` (and its aliases) returns `TimeZoneInfo.Utc`.

Known limitations, with where they occur in tzdata 2026f:

- **History starts in 2006**, roughly as far back as Windows keeps dated rules. Earlier dates use the offset in effect at the start of 2006 (standard time when daylight saving time began shortly before). The cutoff is not configurable. All runtimes.
- **Offsets more than 14 hours from the base offset.** A rule cannot differ from the base offset by more than 14 hours, so such eras get the nearest offset that fits, and the UTC offset is wrong. All runtimes, only in `Pacific/Apia` and `Pacific/Fakaofo` before their switch across the date line on 2011 Dec 30 (UTC-1 instead of UTC-11 or UTC-10).
- **Repeating rules that cannot be written as floating rules.** Rules that repeat forever become one open-ended rule with week-of-month transitions ("second Sunday of March at 02:00"). When the repeating rules cannot be written that way (a day like `Sun>=2` or `Fri>=23`, a time of `24:00`, or a change that falls on another day in standard time), they are generated year by year up to `throughYear` (default: 10 years ahead) and the zone keeps its base offset after that, so the UTC offset is wrong during daylight saving time after `throughYear`. All runtimes: `Africa/Cairo`, `America/Nuuk`, `America/Santiago`, `America/Scoresbysund`, `Asia/Gaza`, `Asia/Hebron`, `Asia/Jerusalem`, `Pacific/Easter`.
- **.NET 11, southern-hemisphere zones east of UTC.** A runtime bug applies standard time to the rest of the year in which UTC-dated rules hand over to a floating rule that starts and ends the year in daylight time. These zones therefore use one rule per calendar year: `Antarctica/Macquarie`, `Australia/Adelaide`, `Australia/Broken_Hill`, `Australia/Hobart`, `Australia/Lord_Howe`, `Australia/Melbourne`, `Australia/Sydney`, `Pacific/Auckland`, `Pacific/Chatham`, `Pacific/Norfolk`. Their offsets and `IsDaylightSavingTime` are still exact, except that a year rule cannot hold a change of the standard offset without daylight saving time: `IsDaylightSavingTime` is wrong in `Pacific/Norfolk` from 2015 Jan 1 to Oct 4 (+11:30 shown as daylight time; the offsets are right).
- **Before .NET 11, `IsDaylightSavingTime` on some change days.** With one rule per day, the UTC offsets are exact, but a day's rule has a single standard offset. On a day where the offset and the standard offset both change, or with two changes, `IsDaylightSavingTime` can be wrong for the shorter part of the day, typically one to four hours. .NET 10, .NET Framework 4.7 and the .NET Standard 2.0 build, on these days (UTC):

  | Zones | Days |
  |---|---|
  | `Asia/Irkutsk`, `Asia/Krasnoyarsk`, `Asia/Omsk`, `Asia/Srednekolymsk`, `Asia/Vladivostok`, `Asia/Yakutsk`, `Asia/Yekaterinburg`, `Europe/Kaliningrad`, `Europe/Kirov`, `Europe/Moscow` | 2011-03-26, 2014-10-25 |
  | `Asia/Barnaul`, `Asia/Chita`, `Asia/Sakhalin`, `Europe/Astrakhan`, `Europe/Ulyanovsk` | 2011-03-26, 2014-10-25, 2016-03-26 |
  | `Asia/Magadan` | 2011-03-26, 2014-10-25, 2016-04-23 |
  | `Asia/Novosibirsk` | 2011-03-26, 2014-10-25, 2016-07-23 |
  | `Asia/Tomsk` | 2011-03-26, 2014-10-25, 2016-05-28 |
  | `Europe/Saratov` | 2011-03-26, 2014-10-25, 2016-12-03 |
  | `Europe/Volgograd` | 2011-03-26, 2014-10-25, 2018-10-27, 2020-12-26 |
  | `Asia/Khandyga`, `Asia/Ust-Nera` | 2011-03-26, 2011-09-12, 2014-10-25 |
  | `Asia/Anadyr`, `Asia/Kamchatka`, `Asia/Novokuznetsk`, `Europe/Samara` | 2010-03-27, 2011-03-26 |
  | `Europe/Minsk` | 2011-03-26 |
  | `Europe/Simferopol` | 2014-03-29, 2014-10-25 |
  | `America/Indiana/Knox`, `America/Indiana/Petersburg`, `America/Indiana/Tell_City`, `America/Indiana/Vincennes`, `America/Indiana/Winamac` | 2006-04-02 |
  | `America/Fort_Nelson`, `America/Grand_Turk` | 2015-03-08 |
  | `America/Eirunepe`, `America/Rio_Branco` | 2013-11-10 |
  | `Asia/Almaty`, `Asia/Qostanay` | 2024-02-29 |
  | `Africa/Casablanca`, `Africa/El_Aaiun` | 2026-09-20 |
  | `Antarctica/Casey` | 2009-10-17, 2010-03-04, 2011-10-27, 2012-02-21, 2018-03-10, 2018-10-06, 2019-10-03, 2021-03-13, 2022-03-12 |
  | `Antarctica/Davis` | 2009-10-17, 2010-03-10, 2011-10-27, 2012-02-21 |
  | `Antarctica/Mawson` | 2009-10-17 |
  | `Africa/Juba` | 2021-01-31 |
  | `Africa/Khartoum` | 2017-10-31 |
  | `Africa/Sao_Tome` | 2018-01-01, 2019-01-01 |
  | `Africa/Tripoli` | 2012-11-09 |
  | `America/Argentina/San_Luis` | 2008-01-21, 2009-10-11 |
  | `America/Cancun` | 2015-02-01 |
  | `America/Caracas` | 2007-12-09, 2016-05-01 |
  | `America/Ciudad_Juarez` | 2022-11-30 |
  | `America/Metlakatla` | 2015-11-01, 2019-01-20 |
  | `America/Nuuk` | 2023-03-26 |
  | `America/Santarem` | 2008-06-24 |
  | `Asia/Famagusta` | 2017-10-28, 2017-10-29 |
  | `Asia/Pyongyang` | 2018-05-04, 2018-05-05 |
  | `Asia/Qyzylorda` | 2018-12-20 |
  | `Atlantic/Stanley` | 2010-09-05 |
  | `Pacific/Bougainville` | 2014-12-27 |
  | `Pacific/Norfolk` | 2015-10-03 |
  | `Pacific/Fakaofo` (.NET 10 only) | 2011-12-30, 2011-12-31 |

- **Runtimes that do not apply a serialized `BaseUtcOffsetDelta`.** The .NET Framework and .NET Standard builds check this once. When a runtime does not apply it, every earlier offset is expressed as a daylight delta from the base offset instead: the UTC offsets stay right, but `IsDaylightSavingTime` is only reliable for the current era, and on a day with a change between two offsets that both differ from the base offset, the shorter part of the day gets either the offset of the longer part or the base offset, whichever is closer. None of the measured runtimes (below) needed this.
- **Measured runtimes.** The results above come from comparing all canonical zones from 2006 to 2036 with `GetRule` (every 30 minutes within 3 hours of each change, every 15 minutes within a day of each change for `IsDaylightSavingTime`, the middle of each stretch, and every 15 minutes around each New Year) on Windows with .NET 11.0.1, .NET 10.0.16, the .NET Framework 4.8 runtime (with the .NET Framework 4.7 build) and .NET 8.0.34 (with the .NET Standard 2.0 build). The .NET Standard 2.0 build on .NET 8 gave the same results as the .NET Framework build. Other runtimes and operating systems were not measured; the time zone code of .NET is the same on Linux and macOS, but the results there are not verified.

## Testing

```
dotnet test
```

Tests use fake HTTP handlers and sample data; no network access is required.

## License

MIT. See [LICENSE.txt](LICENSE.txt).
