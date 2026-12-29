using System.Text.Json;
using GPhotosSync.Data;
using GPhotosSync.Services;
using Xunit;

namespace GPhotosSync.Tests;

public class AuditLogicTests : IDisposable
{
    private readonly string _tempRoot;

    public AuditLogicTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"GPhotosSyncTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    // -------------------------------------------------------------------------
    // P3-17: Parsování data z aria-label (včetně přechodu roku bez uvedeného roku)
    // -------------------------------------------------------------------------

    [Fact]
    public void ParseDateFromAriaLabel_WithExplicitYear_ParsesCorrectly()
    {
        var refTime = new DateTime(2026, 3, 15, 12, 0, 0, DateTimeKind.Utc);
        var dt = GooglePhotosEngine.ParseDateFromAriaLabel("Fotka – 14. října 2025, 16:45", refTime);

        Assert.NotNull(dt);
        Assert.Equal(new DateTime(2025, 10, 14), dt!.Value.Date);
    }

    [Fact]
    public void ParseDateFromAriaLabel_WithoutYear_RollsBackToPreviousYearWhenInFuture()
    {
        // V lednu 2026 se zobrazí fotka z prosince bez uvedeného roku -> musí dostat rok 2025, ne budoucí prosinec 2026
        var refTime = new DateTime(2026, 1, 10, 10, 0, 0, DateTimeKind.Utc);
        var dt = GooglePhotosEngine.ParseDateFromAriaLabel("Fotka – 28. prosince", refTime);

        Assert.NotNull(dt);
        Assert.Equal(2025, dt!.Value.Year);
        Assert.Equal(12, dt.Value.Month);
        Assert.Equal(28, dt.Value.Day);
    }

    [Fact]
    public void ParseDateFromAriaLabel_WithoutYear_KeepsCurrentYearWhenInPast()
    {
        var refTime = new DateTime(2026, 10, 19, 10, 0, 0, DateTimeKind.Utc);
        var dt = GooglePhotosEngine.ParseDateFromAriaLabel("Photo - Oct 16", refTime);

        Assert.NotNull(dt);
        Assert.Equal(2026, dt!.Value.Year);
        Assert.Equal(10, dt.Value.Month);
        Assert.Equal(16, dt.Value.Day);
    }

    // -------------------------------------------------------------------------
    // P2-13: Ověření aktualizační URL a výběru assetu (pouze HTTPS a povolený Gitea server)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("https://gitea.example.org/owner/gphotos-sync/releases/download/v1.0.3/GPhotosSync_Setup.exe", "https://gitea.example.org", true)]
    [InlineData("http://gitea.example.org/owner/gphotos-sync/releases/download/v1.0.3/GPhotosSync_Setup.exe", "https://gitea.example.org", false)]
    [InlineData("https://evil.example.com/GPhotosSync_Setup.exe", "https://gitea.example.org", false)]
    [InlineData("https://gitea.example.org:8443/GPhotosSync_Setup.exe", "https://gitea.example.org", false)]
    [InlineData("https://gitea.example.org/GPhotosSync_Setup.exe", "http://gitea.example.org", false)]
    public void IsAllowedUpdateUrl_EnforcesHttpsAndSameHostPort(string candidateUrl, string serverUrl, bool expected)
    {
        Assert.Equal(expected, UpdateService.IsAllowedUpdateUrl(candidateUrl, serverUrl));
    }

    [Fact]
    public void SelectInstallerAssetUrl_PicksSetupExeOnAllowedHost_RejectsExternalOrHttp()
    {
        var json = """
        [
          {
            "name": "GPhotosSync_Setup.exe",
            "browser_download_url": "https://evil.example.com/GPhotosSync_Setup.exe"
          },
          {
            "name": "other_tool.exe",
            "browser_download_url": "https://gitea.example.org/owner/gphotos-sync/releases/download/v1.1.0/other_tool.exe"
          },
          {
            "name": "GPhotosSync_Setup.exe",
            "browser_download_url": "https://gitea.example.org/owner/gphotos-sync/releases/download/v1.1.0/GPhotosSync_Setup.exe"
          }
        ]
        """;

        using var doc = JsonDocument.Parse(json);
        var selected = UpdateService.SelectInstallerAssetUrl(doc.RootElement, "https://gitea.example.org");

        Assert.Equal("https://gitea.example.org/owner/gphotos-sync/releases/download/v1.1.0/GPhotosSync_Setup.exe", selected);
    }

    // P2-13: GitHub režim (server https://github.com)

    [Theory]
    [InlineData("https://github.com/iahoeu/gphotos-sync/releases/download/v1.0.3/GPhotosSync_Setup.exe", true)]
    [InlineData("https://api.github.com/repos/iahoeu/gphotos-sync/releases/latest", true)]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset/GPhotosSync_Setup.exe", true)]
    [InlineData("https://release-assets.githubusercontent.com/github-production-release-asset/GPhotosSync_Setup.exe", true)]
    [InlineData("http://github.com/iahoeu/gphotos-sync/releases/download/v1.0.3/GPhotosSync_Setup.exe", false)]
    [InlineData("https://github.com:8443/iahoeu/gphotos-sync/releases/download/v1.0.3/GPhotosSync_Setup.exe", false)]
    [InlineData("https://evil.example.com/GPhotosSync_Setup.exe", false)]
    [InlineData("https://github.com.evil.example.com/GPhotosSync_Setup.exe", false)]
    [InlineData("https://gitea.example.org/GPhotosSync_Setup.exe", false)]
    public void IsAllowedUpdateUrl_GitHubMode_AllowsOnlyGitHubHosts(string candidateUrl, bool expected)
    {
        Assert.Equal(expected, UpdateService.IsAllowedUpdateUrl(candidateUrl, "https://github.com"));
        Assert.Equal(expected, UpdateService.IsAllowedUpdateUrl(candidateUrl, "https://www.github.com"));
    }

    [Fact]
    public void SelectInstallerAssetUrl_GitHubMode_PicksSetupExeOfConfiguredRepoOnly()
    {
        var json = """
        [
          { "name": "GPhotosSync_Setup.exe", "browser_download_url": "https://evil.example.com/GPhotosSync_Setup.exe" },
          { "name": "GPhotosSync_Setup.exe", "browser_download_url": "https://github.com/other/repo/releases/download/v1.1.0/GPhotosSync_Setup.exe" },
          { "name": "other_tool.exe", "browser_download_url": "https://github.com/iahoeu/gphotos-sync/releases/download/v1.1.0/other_tool.exe" },
          { "name": "GPhotosSync_Setup.exe", "browser_download_url": "https://github.com/iahoeu/gphotos-sync/releases/download/v1.1.0/GPhotosSync_Setup.exe" }
        ]
        """;

        using var doc = JsonDocument.Parse(json);
        var selected = UpdateService.SelectInstallerAssetUrl(doc.RootElement, "https://github.com", "iahoeu", "gphotos-sync");

        Assert.Equal("https://github.com/iahoeu/gphotos-sync/releases/download/v1.1.0/GPhotosSync_Setup.exe", selected);
    }

    [Fact]
    public void SelectInstallerAssetUrl_GitHubMode_OnlyForeignRepoAsset_ReturnsEmpty()
    {
        var json = """
        [
          { "name": "GPhotosSync_Setup.exe", "browser_download_url": "https://github.com/other/repo/releases/download/v1.1.0/GPhotosSync_Setup.exe" }
        ]
        """;

        using var doc = JsonDocument.Parse(json);
        Assert.Equal(string.Empty, UpdateService.SelectInstallerAssetUrl(doc.RootElement, "https://github.com", "iahoeu", "gphotos-sync"));
    }

    // -------------------------------------------------------------------------
    // P0-1, P0-2, P0-3, P1-6, P1-11, P1-12, P3-18: Rozhodování o mazání a integrita
    // -------------------------------------------------------------------------

    [Fact]
    public void VerifyDownloadFolderIdentity_MissingFolderWithExistingDbRecords_ReturnsFalse()
    {
        var missingDir = Path.Combine(_tempRoot, "NonExistentDiskFolder");
        var cfg = new AppConfig
        {
            DownloadFolder = missingDir,
            FolderId = "folder-123"
        };

        var (ok, err) = cfg.VerifyDownloadFolderIdentity(hasExistingDownloadedRecords: true);
        Assert.False(ok);
        Assert.False(Directory.Exists(missingDir)); // P0-2: Nesmí složku znovu vytvořit!
        Assert.Contains("nebyla nalezena", err);
    }

    [Fact]
    public void VerifyDownloadFolderIdentity_MismatchedMarker_ReturnsFalse()
    {
        var folderA = Path.Combine(_tempRoot, "FolderA");
        var folderB = Path.Combine(_tempRoot, "FolderB");
        Directory.CreateDirectory(folderA);
        Directory.CreateDirectory(folderB);

        var cfg = new AppConfig { DownloadFolder = folderA };
        cfg.InitializeFolderMarker(folderA);
        var expectedFolderId = cfg.FolderId;

        // Simulace podvržené / jiné složky s jiným ID
        File.WriteAllText(Path.Combine(folderB, AppConfig.FolderMarkerFileName), "different-id-999");
        cfg.DownloadFolder = folderB;
        cfg.FolderId = expectedFolderId;

        var (ok, err) = cfg.VerifyDownloadFolderIdentity(hasExistingDownloadedRecords: true);
        Assert.False(ok);
        Assert.Contains("neodpovídá", err);
    }

    [Fact]
    public void DetectMissingLocalFiles_FileMovedToSubfolderOrRenamed_UpdatesPathAndDoesNotDelete()
    {
        var photosDir = Path.Combine(_tempRoot, "Photos");
        var subDir = Path.Combine(photosDir, "Upravene_2026");
        Directory.CreateDirectory(subDir);

        var cfg = new AppConfig
        {
            DownloadFolder = photosDir,
            TwoWayDelete = true,
            MaxAutoDeletesPerCycle = 50
        };
        cfg.InitializeFolderMarker(photosDir);

        var dbPath = Path.Combine(_tempRoot, "sync_move.db");
        var db = new SyncDatabase(dbPath);

        // Vytvoříme soubor přesunutý a přejmenovaný v podsložce se stejným obsahem (hash + velikost)
        var movedFilePath = Path.Combine(subDir, "prejmenovana_fotka.jpg");
        var content = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
        File.WriteAllBytes(movedFilePath, content);
        var hash = ExifService.ComputeFastFileHash(movedFilePath);

        db.UpsertItem(new SyncItemRecord
        {
            MediaKey = "AF1QipMovedPhotoKey123",
            PhotoUrl = "https://photos.google.com/photo/AF1QipMovedPhotoKey123",
            LocalFileName = "puvodni_fotka.jpg",
            FileSize = content.Length,
            FileHash = hash,
            Status = SyncItemStatus.Downloaded,
            UpdatedAt = DateTime.Now
        });

        SyncEngine.DetectMissingLocalFilesForTwoWayDelete(cfg, db);

        var pendingDeletes = db.GetItemsByStatus(SyncItemStatus.PendingRemoteDelete);
        Assert.Empty(pendingDeletes);

        // Ověříme, že se v DB aktualizovala relativní cesta na podsložku
        var updated = db.GetByMediaKey("AF1QipMovedPhotoKey123");
        Assert.NotNull(updated);
        Assert.Equal(Path.Combine("Upravene_2026", "prejmenovana_fotka.jpg"), updated!.LocalFileName);
        Assert.Equal(SyncItemStatus.Downloaded, updated.Status);
    }

    [Fact]
    public void DetectMissingLocalFiles_TrulyDeletedFiles_AreMarkedPendingRemoteDelete()
    {
        var photosDir = Path.Combine(_tempRoot, "PhotosBulk");
        Directory.CreateDirectory(photosDir);

        var cfg = new AppConfig
        {
            DownloadFolder = photosDir,
            TwoWayDelete = true,
            MaxAutoDeletesPerCycle = 3
        };
        cfg.InitializeFolderMarker(photosDir);

        var dbPath = Path.Combine(_tempRoot, "sync_bulk.db");
        var db = new SyncDatabase(dbPath);

        for (int i = 1; i <= 5; i++)
        {
            db.UpsertItem(new SyncItemRecord
            {
                MediaKey = $"AF1QipBulkKey_{i}",
                PhotoUrl = $"https://photos.google.com/photo/AF1QipBulkKey_{i}",
                LocalFileName = $"missing_{i}.jpg",
                FileSize = 1024 + i,
                Status = SyncItemStatus.Downloaded,
                UpdatedAt = DateTime.Now.AddMinutes(-5)
            });
        }

        SyncEngine.DetectMissingLocalFilesForTwoWayDelete(cfg, db);

        var pendingDeletes = db.GetItemsByStatus(SyncItemStatus.PendingRemoteDelete);
        Assert.Equal(5, pendingDeletes.Count);
        Assert.True(pendingDeletes.Count > cfg.MaxAutoDeletesPerCycle);
    }

    [Fact]
    public void IsPhotoUnavailablePage_DoesNotFalsePositiveOn404InBodyText()
    {
        // P1-6: Fotka s názvem IMG_0404.jpg má aktivní prohlížeč -> nesmí být vyhodnocena jako smazaná 404
        Assert.False(GooglePhotosEngine.IsPhotoUnavailablePage(
            currentUrl: "https://photos.google.com/photo/AF1QipTestKey",
            mediaKey: "AF1QipTestKey",
            pageTitle: "Fotky Google",
            headingText: "IMG_0404.jpg",
            hasActivePhotoViewerOrDeleteButton: true));

        // Skutečná chybová stránka 404 bez prohlížeče a bez tlačítka Smazat
        Assert.True(GooglePhotosEngine.IsPhotoUnavailablePage(
            currentUrl: "https://photos.google.com/photo/AF1QipTestKey",
            mediaKey: "AF1QipTestKey",
            pageTitle: "Chyba 404 (Nenalezeno)!!1",
            headingText: "404. That's an error.",
            hasActivePhotoViewerOrDeleteButton: false));
    }

    [Fact]
    public void ValidateDownloadedMediaFile_RejectsStaticJpegOrHtmlWhenVideoExpected()
    {
        var fakeVideoJpg = Path.Combine(_tempRoot, "fake_video.mp4");
        File.WriteAllBytes(fakeVideoJpg, new byte[] { 0xFF, 0xD8, 0xFF, 0xE1, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0, 0 });

        Assert.False(ExifService.ValidateDownloadedMediaFile(fakeVideoJpg, "fake_video.mp4", expectedVideo: true).IsValid);
        Assert.True(ExifService.ValidateDownloadedMediaFile(fakeVideoJpg, "fake_video.jpg", expectedVideo: false).IsValid);

        var validMp4 = Path.Combine(_tempRoot, "real_video.mp4");
        File.WriteAllBytes(validMp4, new byte[] { 0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m' });

        Assert.True(ExifService.ValidateDownloadedMediaFile(validMp4, "real_video.mp4", expectedVideo: true).IsValid);
    }

    [Fact]
    public void ClearSkippedVideos_ResetsOnlyVideoDisabledItems_PreservesBaselineAndCutoff()
    {
        var dbPath = Path.Combine(_tempRoot, "sync_videos.db");
        var db = new SyncDatabase(dbPath);

        db.UpsertItem(new SyncItemRecord
        {
            MediaKey = "key_video",
            PhotoUrl = "https://photos.google.com/photo/key_video",
            LocalFileName = "",
            Status = SyncItemStatus.SkippedInitial,
            SkipReason = SkipReason.VideoDisabled,
            UpdatedAt = DateTime.Now
        });
        db.UpsertItem(new SyncItemRecord
        {
            MediaKey = "key_baseline",
            PhotoUrl = "https://photos.google.com/photo/key_baseline",
            LocalFileName = "",
            Status = SyncItemStatus.SkippedInitial,
            SkipReason = SkipReason.Baseline,
            UpdatedAt = DateTime.Now
        });
        db.UpsertItem(new SyncItemRecord
        {
            MediaKey = "key_cutoff",
            PhotoUrl = "https://photos.google.com/photo/key_cutoff",
            LocalFileName = "",
            Status = SyncItemStatus.SkippedInitial,
            SkipReason = SkipReason.CutoffDate,
            UpdatedAt = DateTime.Now
        });

        int cleared = db.ClearSkippedVideos();
        Assert.Equal(1, cleared);
        Assert.Null(db.GetByMediaKey("key_video"));
        Assert.NotNull(db.GetByMediaKey("key_baseline"));
        Assert.NotNull(db.GetByMediaKey("key_cutoff"));
    }

    [Fact]
    public void SyncDatabase_UnicodeNoCaseCollation_MatchesCzechDiacriticsCaseInsensitively()
    {
        var dbPath = Path.Combine(_tempRoot, "sync_czech.db");
        var db = new SyncDatabase(dbPath);

        db.UpsertItem(new SyncItemRecord
        {
            MediaKey = "AF1QipCzechKey",
            PhotoUrl = "https://photos.google.com/photo/AF1QipCzechKey",
            LocalFileName = "Žluťoučký_kůň_Šumava_ČeskýKrumlov.jpg",
            FileSize = 5000,
            Status = SyncItemStatus.Downloaded,
            UpdatedAt = DateTime.Now
        });

        var found = db.GetByLocalFileName("žluťoučký_kůň_šumava_českýkrumlov.JPG");
        Assert.NotNull(found);
        Assert.Equal("AF1QipCzechKey", found!.MediaKey);
    }

    // -------------------------------------------------------------------------
    // 2. KOLO AUDITU (Claude + ChatGPT + Doplněk): Testy bodů 1, 2, 6, 7
    // -------------------------------------------------------------------------

    [Fact]
    public void ComputeFastFileHash_HashesEntireFileAbove8MiB_DetectsMiddleByteChange()
    {
        // Bod 1: Hash se musí počítat z celého souboru, nikoliv jen ze začátku a konce nad 8 MiB
        int size = 9 * 1024 * 1024; // 9 MiB
        var fileA = Path.Combine(_tempRoot, "largeA.bin");
        var fileB = Path.Combine(_tempRoot, "largeB.bin");

        var buffer = new byte[size];
        buffer[100] = 0xAA;
        buffer[size / 2] = 0x11; // Uprostřed souboru (mimo prvních i posledních 4 MiB)
        File.WriteAllBytes(fileA, buffer);

        buffer[size / 2] = 0x22; // Změna jediného bajtu uprostřed
        File.WriteAllBytes(fileB, buffer);

        var hashA = ExifService.ComputeFastFileHash(fileA);
        var hashB = ExifService.ComputeFastFileHash(fileB);

        Assert.NotEqual(hashA, hashB);
    }

    [Fact]
    public void DetectMissingLocalFiles_HashTakesPriorityOverNameAndSize()
    {
        // Bod 1: Hash musí mít přednost před názvem + velikostí
        var photosDir = Path.Combine(_tempRoot, "PhotosHashPriority");
        var subWrong = Path.Combine(photosDir, "SubWrong");
        var subRight = Path.Combine(photosDir, "SubRight");
        Directory.CreateDirectory(subWrong);
        Directory.CreateDirectory(subRight);

        var cfg = new AppConfig
        {
            DownloadFolder = photosDir,
            TwoWayDelete = true,
            MaxAutoDeletesPerCycle = 50
        };
        cfg.InitializeFolderMarker(photosDir);

        var dbPath = Path.Combine(_tempRoot, "sync_hash_prio.db");
        var db = new SyncDatabase(dbPath);

        // V SubWrong je soubor se STEJNÝM názvem a STEJNOU velikostí, ale JINÝM obsahem (hashem)
        var wrongPath = Path.Combine(subWrong, "IMG_100.jpg");
        var wrongBytes = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 99 };
        File.WriteAllBytes(wrongPath, wrongBytes);

        // V SubRight je přejmenovaný soubor se SPRÁVNÝM obsahem (hashem) a velikostí
        var rightPath = Path.Combine(subRight, "renamed_holiday.jpg");
        var rightBytes = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 42 };
        File.WriteAllBytes(rightPath, rightBytes);
        var rightHash = ExifService.ComputeFastFileHash(rightPath);

        db.UpsertItem(new SyncItemRecord
        {
            MediaKey = "AF1QipHashPrioKey",
            PhotoUrl = "https://photos.google.com/photo/AF1QipHashPrioKey",
            LocalFileName = "IMG_100.jpg",
            FileSize = rightBytes.Length,
            FileHash = rightHash,
            Status = SyncItemStatus.Downloaded,
            UpdatedAt = DateTime.Now.AddMinutes(-10)
        });

        SyncEngine.DetectMissingLocalFilesForTwoWayDelete(cfg, db);

        var updated = db.GetByMediaKey("AF1QipHashPrioKey");
        Assert.NotNull(updated);
        Assert.Equal(SyncItemStatus.Downloaded, updated!.Status);
        Assert.Equal(Path.Combine("SubRight", "renamed_holiday.jpg"), updated.LocalFileName);
    }

    [Fact]
    public void DetectMissingLocalFiles_AmbiguousCandidatesWithoutHash_DoesNotDeleteAndReports()
    {
        // Bod 1: Nejednoznačná shoda (víc kandidátů, chybí hash) = nemazat a nahlásit
        var photosDir = Path.Combine(_tempRoot, "PhotosAmbiguous");
        var sub1 = Path.Combine(photosDir, "A");
        var sub2 = Path.Combine(photosDir, "B");
        Directory.CreateDirectory(sub1);
        Directory.CreateDirectory(sub2);

        var cfg = new AppConfig
        {
            DownloadFolder = photosDir,
            TwoWayDelete = true,
            MaxAutoDeletesPerCycle = 50
        };
        cfg.InitializeFolderMarker(photosDir);

        var dbPath = Path.Combine(_tempRoot, "sync_ambig.db");
        var db = new SyncDatabase(dbPath);

        File.WriteAllBytes(Path.Combine(sub1, "cand1.jpg"), new byte[128]);
        File.WriteAllBytes(Path.Combine(sub2, "cand2.jpg"), new byte[128]);

        db.UpsertItem(new SyncItemRecord
        {
            MediaKey = "AF1QipNoHashAmbiguous",
            PhotoUrl = "https://photos.google.com/photo/AF1QipNoHashAmbiguous",
            LocalFileName = "original_missing.jpg",
            FileSize = 128,
            FileHash = "", // Chybí hash
            Status = SyncItemStatus.Downloaded,
            UpdatedAt = DateTime.Now.AddMinutes(-10)
        });

        var res = SyncEngine.DetectMissingLocalFilesForTwoWayDelete(cfg, db);

        Assert.Equal(0, res.MissingMarkedCount);
        Assert.Equal(1, res.AmbiguousSkippedCount);
        Assert.Empty(db.GetItemsByStatus(SyncItemStatus.PendingRemoteDelete));
        Assert.Equal(SyncItemStatus.Downloaded, db.GetByMediaKey("AF1QipNoHashAmbiguous")!.Status);
    }

    [Theory]
    [InlineData(@"C:\Photos", @"C:\Photos", @"C:\Users\Test\AppData\Local\GPhotosSync", false)] // Shodná složka
    [InlineData(@"C:\Photos\App", @"C:\Photos", @"C:\Users\Test\AppData\Local\GPhotosSync", false)] // Instalační složka je podsložkou fotek
    [InlineData(@"C:\App", @"C:\App\Photos", @"C:\Users\Test\AppData\Local\GPhotosSync", false)] // Složka fotek je podsložkou instalace
    [InlineData(@"C:\App", @"C:\Users\Test\AppData\Local\GPhotosSync\Fotky", @"C:\Users\Test\AppData\Local\GPhotosSync", false)] // Fotky uvnitř LocalAppData\GPhotosSync
    [InlineData(@"C:\", @"D:\Photos", @"C:\Users\Test\AppData\Local\GPhotosSync", false)] // Kořen disku
    [InlineData(@"C:\Users\Test\AppData\Local\Programs\GPhotosSync", @"D:\MojeFotky", @"C:\Users\Test\AppData\Local\GPhotosSync", true)] // Oddělené bezpečné složky
    public void InstallerValidateInstallationPaths_BlocksOverlappingAndRootPaths(
        string installDir,
        string photosDir,
        string appDataDir,
        bool expectedValid)
    {
        // Bod 2: Instalátor nesmí povolit překrývající se složky ani kořen disku
        var check = GPhotosSync.Installer.InstallerForm.ValidateInstallationPaths(installDir, photosDir, appDataDir);
        Assert.Equal(expectedValid, check.IsValid);
    }

    [Fact]
    public void NormalizePathKey_PreservesLeadingDotsInFileNames_StripsOnlyDotSlashPrefix()
    {
        // Bod 6: NormalizePathKey nesmí mazat úvodní tečky z názvu souboru (.hidden.jpg), pouze prefix .\ nebo ./
        Assert.Equal(".hidden.jpg", SyncDatabase.NormalizePathKey(".hidden.jpg"));
        Assert.Equal("..double_dot.jpg", SyncDatabase.NormalizePathKey("..double_dot.jpg"));
        Assert.Equal(".hidden.jpg", SyncDatabase.NormalizePathKey(@".\.hidden.jpg"));
        Assert.Equal(".hidden.jpg", SyncDatabase.NormalizePathKey("./.hidden.jpg"));
        Assert.Equal(Path.Combine("Podslozka", ".hidden.jpg"), SyncDatabase.NormalizePathKey(@".\Podslozka\.hidden.jpg"));
    }

    [Fact]
    public void BulkDeleteSafeguard_PersistsBatchInDb_SurvivesPartialRestore_AndScopesApproveAndCancel()
    {
        // Bod 7 + Doplněk:
        // - Blokovanou dávku uložit trvale do DB
        // - Částečná obnova souborů pojistku neuvolní
        // - Potvrzení platí jen pro uloženou dávku (nerozšíří se na další smazané fotky)
        // - Zrušení odpojí jen tuto dávku (Status 2), nikoliv Status 0
        var dbPath = Path.Combine(_tempRoot, "sync_batch_persist.db");
        var db = new SyncDatabase(dbPath);

        // 1 položka zůstává normálně stažená (Status 0)
        db.UpsertItem(new SyncItemRecord
        {
            MediaKey = "keep_downloaded_1",
            PhotoUrl = "https://photos.google.com/photo/keep_downloaded_1",
            LocalFileName = "keep.jpg",
            Status = SyncItemStatus.Downloaded,
            UpdatedAt = DateTime.Now
        });

        // 4 položky odebrány najednou (limit pojistky nastavíme na 3)
        for (int i = 1; i <= 4; i++)
        {
            db.UpsertItem(new SyncItemRecord
            {
                MediaKey = $"batch_item_{i}",
                PhotoUrl = $"https://photos.google.com/photo/batch_item_{i}",
                LocalFileName = $"del_{i}.jpg",
                Status = SyncItemStatus.PendingRemoteDelete,
                UpdatedAt = DateTime.Now
            });
        }

        var eval1 = db.EvaluateOrLockBulkDeleteBatch(maxAutoDeletes: 3);
        Assert.True(eval1.IsBlocked);
        Assert.False(string.IsNullOrWhiteSpace(eval1.BlockedBatchId));
        Assert.Equal(4, eval1.BlockedItems.Count);
        string batchId = eval1.BlockedBatchId!;

        // Simulace částečné obnovy 2 souborů na disku (zůstávají jen 2 < maxAutoDeletes 3) -> pojistka se NESMÍ uvolnit!
        db.UpdateStatus("batch_item_1", SyncItemStatus.Downloaded);
        db.UpdateStatus("batch_item_2", SyncItemStatus.Downloaded);

        // Simulace restartu aplikace (nová instance SyncDatabase nad stejným souborem)
        var dbAfterRestart = new SyncDatabase(dbPath);
        var evalAfterPartialRestore = dbAfterRestart.EvaluateOrLockBulkDeleteBatch(maxAutoDeletes: 3);
        Assert.True(evalAfterPartialRestore.IsBlocked);
        Assert.Equal(batchId, evalAfterPartialRestore.BlockedBatchId);
        Assert.Equal(2, evalAfterPartialRestore.BlockedItems.Count);

        // Mezitím přibyla 1 další smazaná fotka mimo zablokovanou dávku
        dbAfterRestart.UpsertItem(new SyncItemRecord
        {
            MediaKey = "extra_new_delete",
            PhotoUrl = "https://photos.google.com/photo/extra_new_delete",
            LocalFileName = "extra.jpg",
            Status = SyncItemStatus.PendingRemoteDelete,
            UpdatedAt = DateTime.Now
        });

        // Uživatel potvrdí zablokovanou dávku -> schválí se POUZE 2 položky v této dávce, nikoliv extra_new_delete!
        int approvedCount = dbAfterRestart.ApproveBulkDeleteBatch(batchId);
        Assert.Equal(2, approvedCount);

        var evalApproved = dbAfterRestart.EvaluateOrLockBulkDeleteBatch(maxAutoDeletes: 3);
        Assert.False(evalApproved.IsBlocked);
        Assert.Equal(2, evalApproved.ReadyToDeleteItems.Count);
        Assert.DoesNotContain(evalApproved.ReadyToDeleteItems, i => i.MediaKey == "extra_new_delete");

        // Test zrušení dávky: odpojí jen danou dávku, nikdy nezasáhne Status 0 (keep_downloaded_1) ani extra_new_delete
        int canceledCount = dbAfterRestart.CancelBulkDeleteBatch(batchId);
        Assert.Equal(2, canceledCount);
        Assert.Equal(SyncItemStatus.Downloaded, dbAfterRestart.GetByMediaKey("keep_downloaded_1")!.Status);
        Assert.Equal(SyncItemStatus.PendingRemoteDelete, dbAfterRestart.GetByMediaKey("extra_new_delete")!.Status);
        Assert.Equal(SyncItemStatus.SkippedInitial, dbAfterRestart.GetByMediaKey("batch_item_3")!.Status);
        Assert.Equal(SkipReason.RestoreRequested, dbAfterRestart.GetByMediaKey("batch_item_3")!.SkipReason); // stáhne se zpět
    }

    // -------------------------------------------------------------------------
    // 3. KOLO AUDITU: identita souboru jen přes hash, chyba čtení = nemazat, identita složky v DB
    // -------------------------------------------------------------------------

    private (AppConfig Cfg, SyncDatabase Db, string PhotosDir) CreateTwoWaySetup(string name)
    {
        var photosDir = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(photosDir);
        var cfg = new AppConfig { DownloadFolder = photosDir, TwoWayDelete = true, MaxAutoDeletesPerCycle = 50 };
        cfg.InitializeFolderMarker(photosDir);
        var db = new SyncDatabase(Path.Combine(_tempRoot, name + ".db"));
        return (cfg, db, photosDir);
    }

    private static SyncItemRecord Record(string key, string fileName, long size, string hash = "") => new()
    {
        MediaKey = key,
        PhotoUrl = $"https://photos.google.com/photo/{key}",
        LocalFileName = fileName,
        FileSize = size,
        FileHash = hash,
        Status = SyncItemStatus.Downloaded,
        UpdatedAt = DateTime.Now.AddMinutes(-10)
    };

    [Fact]
    public void DetectMissing_WithoutHash_SameNameAndSizeIsNotIdentity_NothingQueuedForDelete()
    {
        // A smazána, B přejmenována na sub.jpg (stejná velikost). Bez hashe nesmí B skončit v koši.
        var (cfg, db, dir) = CreateTwoWaySetup("NoHashSwap");
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        File.WriteAllBytes(Path.Combine(dir, "sub", "a.jpg"), new byte[] { 2, 2, 2, 2 }); // obsah B
        db.UpsertItem(Record("AF1QipKeyA_000000000", "a.jpg", 4));
        db.UpsertItem(Record("AF1QipKeyB_000000000", "b.jpg", 4));

        var res = SyncEngine.DetectMissingLocalFilesForTwoWayDelete(cfg, db);

        Assert.True(res.SearchCompleted);
        Assert.Empty(db.GetItemsByStatus(SyncItemStatus.PendingRemoteDelete));
        Assert.Equal("b.jpg", db.GetByMediaKey("AF1QipKeyB_000000000")!.LocalFileName);
        Assert.Equal("a.jpg", db.GetByMediaKey("AF1QipKeyA_000000000")!.LocalFileName);
    }

    [Fact]
    public void DetectMissing_WithHashes_RenamedFileClaimedByHashOwner_DeletedFileQueued()
    {
        var (cfg, db, dir) = CreateTwoWaySetup("HashSwap");
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        var renamed = Path.Combine(dir, "sub", "a.jpg");
        File.WriteAllBytes(renamed, new byte[] { 2, 2, 2, 2 }); // obsah B
        var hashB = ExifService.ComputeFastFileHash(renamed);
        var hashA = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(new byte[] { 1, 1, 1, 1 }));
        db.UpsertItem(Record("AF1QipKeyA_000000000", "a.jpg", 4, hashA));
        db.UpsertItem(Record("AF1QipKeyB_000000000", "b.jpg", 4, hashB));

        SyncEngine.DetectMissingLocalFilesForTwoWayDelete(cfg, db);

        var b = db.GetByMediaKey("AF1QipKeyB_000000000")!;
        Assert.Equal(SyncItemStatus.Downloaded, b.Status);
        Assert.Equal(Path.Combine("sub", "a.jpg"), b.LocalFileName);
        Assert.Equal(SyncItemStatus.PendingRemoteDelete, db.GetByMediaKey("AF1QipKeyA_000000000")!.Status);
    }

    [Fact]
    public void DetectMissing_CandidateFileLocked_IdentityUnverifiable_NotQueuedForDelete()
    {
        var (cfg, db, dir) = CreateTwoWaySetup("LockedCandidate");
        var renamed = Path.Combine(dir, "prejmenovana.jpg");
        File.WriteAllBytes(renamed, new byte[] { 5, 6, 7, 8 });
        var hash = ExifService.ComputeFastFileHash(renamed);
        db.UpsertItem(Record("AF1QipLocked_0000000", "puvodni.jpg", 4, hash));

        using (new FileStream(renamed, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var res = SyncEngine.DetectMissingLocalFilesForTwoWayDelete(cfg, db);
            Assert.Equal(1, res.AmbiguousSkippedCount);
        }

        Assert.Equal(SyncItemStatus.Downloaded, db.GetByMediaKey("AF1QipLocked_0000000")!.Status);
    }

    [Fact]
    public void DetectMissing_BackfillsHashForExistingLegacyFiles()
    {
        var (cfg, db, dir) = CreateTwoWaySetup("Backfill");
        var path = Path.Combine(dir, "stara.jpg");
        File.WriteAllBytes(path, new byte[] { 9, 9, 9 });
        db.UpsertItem(Record("AF1QipLegacy_0000000", "stara.jpg", 3));

        SyncEngine.DetectMissingLocalFilesForTwoWayDelete(cfg, db);

        Assert.Equal(ExifService.ComputeFastFileHash(path), db.GetByMediaKey("AF1QipLegacy_0000000")!.FileHash);
    }

    [Fact]
    public void VerifyFolderSafety_FolderIdStoredInDbMismatch_BlocksSync()
    {
        // Např. obnova configu ze zálohy ukazující na dřívější složku s vlastním platným markerem
        var (cfg, db, dir) = CreateTwoWaySetup("DbFolderId");
        File.WriteAllBytes(Path.Combine(dir, "x.jpg"), new byte[] { 1 });
        db.UpsertItem(Record("AF1QipFolderId_00000", "x.jpg", 1));

        Assert.True(SyncEngine.VerifyFolderAndConfigSafety(cfg, db, out _));
        Assert.Equal(cfg.FolderId, db.GetState(SyncEngine.StateKeyFolderId));

        var oldDir = Path.Combine(_tempRoot, "DbFolderIdOld");
        Directory.CreateDirectory(oldDir);
        var oldCfg = new AppConfig { DownloadFolder = oldDir, TwoWayDelete = true };
        oldCfg.InitializeFolderMarker(oldDir, generateNewId: true);

        Assert.False(SyncEngine.VerifyFolderAndConfigSafety(oldCfg, db, out var err));
        Assert.Contains("evidence", err);
    }

    // -------------------------------------------------------------------------
    // 4. KOLO AUDITU
    // -------------------------------------------------------------------------

    private static string Sha(byte[] data) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));

    [Fact]
    public void DetectMissing_FileMovedOntoOriginalPathOfDeletedPhoto_IsRecognizedAndNotTrashed()
    {
        // A smazána, B přesunuta přímo na a.jpg (stejná velikost). B nesmí do koše, A ano.
        var (cfg, db, dir) = CreateTwoWaySetup("MoveOntoPath");
        var bytesA = new byte[] { 1, 1, 1, 1 };
        var bytesB = new byte[] { 2, 2, 2, 2 };
        File.WriteAllBytes(Path.Combine(dir, "a.jpg"), bytesB);
        db.UpsertItem(Record("AF1QipKeyA_000000000", "a.jpg", 4, Sha(bytesA)));
        db.UpsertItem(Record("AF1QipKeyB_000000000", "b.jpg", 4, Sha(bytesB)));

        var res = SyncEngine.DetectMissingLocalFilesForTwoWayDelete(cfg, db);

        Assert.True(res.SearchCompleted);
        var b = db.GetByMediaKey("AF1QipKeyB_000000000")!;
        Assert.Equal(SyncItemStatus.Downloaded, b.Status);
        Assert.Equal("a.jpg", b.LocalFileName);
        Assert.Equal(SyncItemStatus.PendingRemoteDelete, db.GetByMediaKey("AF1QipKeyA_000000000")!.Status);
    }

    [Fact]
    public void DetectMissing_FileOnPathWithoutHashAndSameSizeAsMissing_NothingQueued()
    {
        var (cfg, db, dir) = CreateTwoWaySetup("MoveOntoPathNoHash");
        File.WriteAllBytes(Path.Combine(dir, "a.jpg"), new byte[] { 2, 2, 2, 2 });
        db.UpsertItem(Record("AF1QipKeyA_000000000", "a.jpg", 4));
        db.UpsertItem(Record("AF1QipKeyB_000000000", "b.jpg", 4, Sha(new byte[] { 2, 2, 2, 2 })));

        SyncEngine.DetectMissingLocalFilesForTwoWayDelete(cfg, db);

        Assert.Empty(db.GetItemsByStatus(SyncItemStatus.PendingRemoteDelete));
    }

    [Fact]
    public void DetectMissing_EditedInPlace_StaysDownloaded()
    {
        // Úprava na místě (jiná velikost i hash) není smazání
        var (cfg, db, dir) = CreateTwoWaySetup("EditedInPlace");
        File.WriteAllBytes(Path.Combine(dir, "a.jpg"), new byte[] { 7, 7, 7, 7, 7, 7 });
        db.UpsertItem(Record("AF1QipKeyA_000000000", "a.jpg", 4, Sha(new byte[] { 1, 1, 1, 1 })));
        db.UpsertItem(Record("AF1QipKeyC_000000000", "c.jpg", 9, Sha(new byte[9])));

        SyncEngine.DetectMissingLocalFilesForTwoWayDelete(cfg, db);

        Assert.Equal(SyncItemStatus.Downloaded, db.GetByMediaKey("AF1QipKeyA_000000000")!.Status);
        Assert.Equal(SyncItemStatus.PendingRemoteDelete, db.GetByMediaKey("AF1QipKeyC_000000000")!.Status);
    }

    [Fact]
    public void DetectMissing_RenamedAndEdited_IsTreatedAsDeleted_DocumentedBehaviour()
    {
        var (cfg, db, dir) = CreateTwoWaySetup("RenamedEdited");
        File.WriteAllBytes(Path.Combine(dir, "upravena.jpg"), new byte[] { 3, 3, 3, 3, 3 });
        db.UpsertItem(Record("AF1QipKeyA_000000000", "a.jpg", 4, Sha(new byte[] { 1, 1, 1, 1 })));

        SyncEngine.DetectMissingLocalFilesForTwoWayDelete(cfg, db);

        Assert.Equal(SyncItemStatus.PendingRemoteDelete, db.GetByMediaKey("AF1QipKeyA_000000000")!.Status);
    }

    [Fact]
    public void DetectMissing_DuplicateHashCopies_PrefersSameName()
    {
        var (cfg, db, dir) = CreateTwoWaySetup("DuplicateHash");
        var bytes = new byte[] { 4, 4, 4 };
        Directory.CreateDirectory(Path.Combine(dir, "x"));
        Directory.CreateDirectory(Path.Combine(dir, "y"));
        File.WriteAllBytes(Path.Combine(dir, "x", "kopie.jpg"), bytes);
        File.WriteAllBytes(Path.Combine(dir, "y", "a.jpg"), bytes);
        db.UpsertItem(Record("AF1QipKeyA_000000000", "a.jpg", 3, Sha(bytes)));

        SyncEngine.DetectMissingLocalFilesForTwoWayDelete(cfg, db);

        Assert.Equal(Path.Combine("y", "a.jpg"), db.GetByMediaKey("AF1QipKeyA_000000000")!.LocalFileName);
    }

    [Fact]
    public void DetectMissing_HashedRecordsClaimFilesBeforeHashlessRecordsAreEvaluated()
    {
        // Záznam bez hashe by jinak kvůli souboru shodné velikosti zůstal "nejednoznačný",
        // ale soubor prokazatelně patří záznamu s hashem -> záznam bez hashe je opravdu smazaný.
        var (cfg, db, dir) = CreateTwoWaySetup("HashedFirst");
        var bytesB = new byte[] { 6, 6, 6, 6 };
        File.WriteAllBytes(Path.Combine(dir, "prejmenovana_b.jpg"), bytesB);
        db.UpsertItem(Record("AF1QipNoHashA_000000", "a.jpg", 4));
        db.UpsertItem(Record("AF1QipHashedB_000000", "b.jpg", 4, Sha(bytesB)));

        SyncEngine.DetectMissingLocalFilesForTwoWayDelete(cfg, db);

        Assert.Equal("prejmenovana_b.jpg", db.GetByMediaKey("AF1QipHashedB_000000")!.LocalFileName);
        Assert.Equal(SyncItemStatus.PendingRemoteDelete, db.GetByMediaKey("AF1QipNoHashA_000000")!.Status);
    }

    [Fact]
    public void DetectMissing_FolderIdentityFails_SearchNotCompleted_PendingItemsUntouched()
    {
        var (cfg, db, dir) = CreateTwoWaySetup("SearchAbort");
        db.UpsertItem(Record("AF1QipPending_000000", "gone.jpg", 4, Sha(new byte[] { 1, 2, 3, 4 })));
        db.UpdateStatus("AF1QipPending_000000", SyncItemStatus.PendingRemoteDelete);
        File.Delete(Path.Combine(dir, AppConfig.FolderMarkerFileName)); // složka mohla být nahrazena

        var res = SyncEngine.DetectMissingLocalFilesForTwoWayDelete(cfg, db);

        Assert.False(res.SearchCompleted);
    }

    [Theory]
    [InlineData("2026-10-18", "2026-10-19", true)]   // starší než den instalace
    [InlineData("2026-10-19", "2026-10-19", false)]  // den instalace -> stáhnout
    [InlineData("2026-10-20", "2026-10-19", false)]  // novější -> stáhnout
    [InlineData(null, "2026-10-19", true)]           // bez data -> do výchozího stavu
    public void BelongsToBaseline_ExcludesInstallDayAndNewer(string? taken, string installed, bool expected)
    {
        DateTime? t = taken == null ? null : DateTime.Parse(taken);
        Assert.Equal(expected, SyncEngine.BelongsToBaseline(t, DateTime.Parse(installed).AddHours(14)));
    }

    [Fact]
    public void TimelineScanProgress_ResumeSeekStepsDoNotConsumeScanLimit()
    {
        var p = new TimelineScanProgress(maxScanSteps: 3, scanAllHistory: true, hasResumeKey: true, maxResumeSeekSteps: 10);
        for (int i = 0; i < 5; i++)
        {
            Assert.True(p.CanContinue);
            p.RecordStep(newlyAddedItems: 20, newUnseenCandidates: 0); // posun k místu minulého skenu
        }
        Assert.Equal(0, p.ScanSteps);
        p.MarkResumeKeyReached();
        p.RecordStep(20, 5);
        p.RecordStep(20, 5);
        Assert.True(p.CanContinue);
        p.RecordStep(20, 5);
        Assert.False(p.CanContinue);
        Assert.Equal(3, p.ScanSteps);
    }

    [Fact]
    public void TimelineScanProgress_SeekCapStopsWhenResumeKeyNeverFound()
    {
        var p = new TimelineScanProgress(maxScanSteps: 3, scanAllHistory: true, hasResumeKey: true, maxResumeSeekSteps: 4);
        int steps = 0;
        while (p.CanContinue) { p.RecordStep(20, 0); steps++; }
        Assert.Equal(7, steps);
        Assert.False(p.PassedResumeKey);
    }

    [Fact]
    public void TimelineScanProgress_KnownLayerStopsOnlyAfterPassingResumeKey()
    {
        var p = new TimelineScanProgress(maxScanSteps: 50, scanAllHistory: false, hasResumeKey: true);
        for (int i = 0; i < 5; i++)
            Assert.Equal(TimelineScanDecision.Continue, p.RecordStep(20, 0));

        p.MarkResumeKeyReached();
        Assert.Equal(TimelineScanDecision.Continue, p.RecordStep(20, 0));
        Assert.Equal(TimelineScanDecision.Continue, p.RecordStep(20, 0));
        Assert.Equal(TimelineScanDecision.KnownBoundaryReached, p.RecordStep(20, 0));
    }

    [Fact]
    public void TimelineScanProgress_NoNewItemsSignalsPossibleEndThenGiveUp()
    {
        var p = new TimelineScanProgress(maxScanSteps: 50, scanAllHistory: true, hasResumeKey: false);
        for (int i = 0; i < 10; i++) p.RecordStep(20, 20);
        TimelineScanDecision d = TimelineScanDecision.Continue;
        for (int i = 0; i < 4; i++) d = p.RecordStep(0, 0);
        Assert.Equal(TimelineScanDecision.PossibleEnd, d);
        Assert.False(p.ShouldGiveUpWithoutConfirmedEnd);
        for (int i = 0; i < 4; i++) p.RecordStep(0, 0);
        Assert.True(p.ShouldGiveUpWithoutConfirmedEnd);
    }

    [Fact]
    public void AppConfig_OverlapsAppDataFolder_BlocksInsideAndParent()
    {
        Assert.True(AppConfig.OverlapsAppDataFolder(Path.Combine(AppConfig.AppDataFolder, "WebViewProfile", "Photos")));
        Assert.True(AppConfig.OverlapsAppDataFolder(Path.GetDirectoryName(AppConfig.AppDataFolder)!));
        Assert.False(AppConfig.OverlapsAppDataFolder(Path.Combine(_tempRoot, "Fotky")));
    }

    [Fact]
    public void DetectMissing_DisplacedOwnerIsQueuedWithoutPath_SoOtherFileCannotBlockIt()
    {
        var (cfg, db, dir) = CreateTwoWaySetup("DisplacedOwner");
        var bytesA = new byte[] { 1, 1, 1, 1 };
        var bytesB = new byte[] { 2, 2, 2, 2 };
        File.WriteAllBytes(Path.Combine(dir, "a.jpg"), bytesB); // A smazána, B přesunuta na a.jpg
        db.UpsertItem(Record("AF1QipKeyA_000000000", "a.jpg", 4, Sha(bytesA)));
        db.UpsertItem(Record("AF1QipKeyB_000000000", "b.jpg", 4, Sha(bytesB)));

        SyncEngine.DetectMissingLocalFilesForTwoWayDelete(cfg, db);

        var a = db.GetByMediaKey("AF1QipKeyA_000000000")!;
        Assert.Equal(SyncItemStatus.PendingRemoteDelete, a.Status);
        Assert.Equal(string.Empty, a.LocalFileName);

        // Další cyklus nesmí záznam A vrátit do stavu Downloaded kvůli souboru fotky B
        SyncEngine.DetectMissingLocalFilesForTwoWayDelete(cfg, db);
        Assert.Equal(SyncItemStatus.PendingRemoteDelete, db.GetByMediaKey("AF1QipKeyA_000000000")!.Status);
    }

    [Fact]
    public void DetectMissing_PersistentMissingRecord_DoesNotStarveHashBackfill()
    {
        var (cfg, db, dir) = CreateTwoWaySetup("BackfillWhileMissing");
        var path = Path.Combine(dir, "stara.jpg");
        File.WriteAllBytes(path, new byte[] { 9, 9, 9 });
        db.UpsertItem(Record("AF1QipLegacy_0000000", "stara.jpg", 3));
        db.UpsertItem(Record("AF1QipNoSize_0000000", "nezname.jpg", 0)); // trvale nejednoznačný

        SyncEngine.DetectMissingLocalFilesForTwoWayDelete(cfg, db);

        Assert.Equal(ExifService.ComputeFastFileHash(path), db.GetByMediaKey("AF1QipLegacy_0000000")!.FileHash);
    }

    [Fact]
    public void DetectMissing_ForeignFileOnHashlessPath_IsNotBackfilledAsItsIdentity()
    {
        // Záznam A bez hashe (velikost 5); na jeho cestu se přesunula chybějící fotka B (velikost 4).
        // Hash B se nesmí zapsat jako identita A a B nesmí do koše.
        var (cfg, db, dir) = CreateTwoWaySetup("ForeignOnHashless");
        var bytesB = new byte[] { 2, 2, 2, 2 };
        File.WriteAllBytes(Path.Combine(dir, "a.jpg"), bytesB);
        db.UpsertItem(Record("AF1QipKeyA_000000000", "a.jpg", 5));
        db.UpsertItem(Record("AF1QipKeyB_000000000", "b.jpg", 4, Sha(bytesB)));

        SyncEngine.DetectMissingLocalFilesForTwoWayDelete(cfg, db);

        Assert.Equal(string.Empty, db.GetByMediaKey("AF1QipKeyA_000000000")!.FileHash);
        Assert.Empty(db.GetItemsByStatus(SyncItemStatus.PendingRemoteDelete));
    }

    // -------------------------------------------------------------------------
    // 5. KOLO AUDITU
    // -------------------------------------------------------------------------

    [Fact]
    public void ValidateDownloadedMediaFile_RejectsJsonAndTextErrorResponses()
    {
        var json = Path.Combine(_tempRoot, "chyba.jpg");
        File.WriteAllText(json, "{\"error\":{\"code\":403,\"message\":\"Forbidden\"}}");
        Assert.False(ExifService.ValidateDownloadedMediaFile(json, "chyba.jpg", expectedVideo: false).IsValid);

        var text = Path.Combine(_tempRoot, "gone.mts");
        File.WriteAllText(text, "Gone: the requested resource is no longer available " + new string('x', 400));
        Assert.False(ExifService.ValidateDownloadedMediaFile(text, "gone.mts", expectedVideo: true).IsValid);
    }

    [Theory]
    [InlineData(new byte[] { 0x49, 0x49, 0x2A, 0x00, 8, 0, 0, 0 })]                    // TIFF / DNG / NEF
    [InlineData(new byte[] { 0x4D, 0x4D, 0x00, 0x2A, 0, 0, 0, 8 })]                    // TIFF big-endian
    [InlineData(new byte[] { 0, 0, 0, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'h', (byte)'e', (byte)'i', (byte)'c' })] // HEIC
    [InlineData(new byte[] { 0x1A, 0x45, 0xDF, 0xA3, 0, 0, 0, 0 })]                    // MKV / WebM
    public void IsKnownMediaHeader_AcceptsCommonPhotoAndVideoFormats(byte[] header)
    {
        Assert.True(ExifService.IsKnownMediaHeader(header));
    }

    [Fact]
    public void BindEvidenceToAccount_AccountChange_UnlinksPreviousEvidence()
    {
        var db = new SyncDatabase(Path.Combine(_tempRoot, "account.db"));
        db.UpsertItem(Record("AF1QipAccount_000000", "a.jpg", 4, Sha(new byte[] { 1, 2, 3, 4 })));

        Assert.Equal(0, SyncEngine.BindEvidenceToAccount(db, "prvni@gmail.com"));   // první spárování
        Assert.Equal(0, SyncEngine.BindEvidenceToAccount(db, "PRVNI@gmail.com"));   // stejný účet
        Assert.Equal(SyncItemStatus.Downloaded, db.GetByMediaKey("AF1QipAccount_000000")!.Status);

        Assert.Equal(1, SyncEngine.BindEvidenceToAccount(db, "druhy@gmail.com"));   // jiný účet
        Assert.Equal(SyncItemStatus.SkippedInitial, db.GetByMediaKey("AF1QipAccount_000000")!.Status);
        Assert.Equal("druhy@gmail.com", db.GetState(SyncEngine.StateKeyAccountEmail));
    }

    [Fact]
    public void ValidateDownloadedMediaFile_UnknownBinaryFormat_IsAcceptedNotBlockedForever()
    {
        var mov = Path.Combine(_tempRoot, "stare.mov");
        File.WriteAllBytes(mov, new byte[] { 0, 0, 0, 8, (byte)'j', (byte)'u', (byte)'n', (byte)'k', 0, 0, 0, 0 });
        Assert.True(ExifService.ValidateDownloadedMediaFile(mov, "stare.mov", expectedVideo: true).IsValid);

        var unknownRaw = Path.Combine(_tempRoot, "neznamy.x3f");
        File.WriteAllBytes(unknownRaw, new byte[] { (byte)'F', (byte)'O', (byte)'V', (byte)'b', 0, 0, 2, 0, 1, 0 });
        Assert.True(ExifService.ValidateDownloadedMediaFile(unknownRaw, "neznamy.x3f", expectedVideo: false).IsValid);
    }

    [Theory]
    [InlineData("Jan.Novak+fotky@googlemail.com", "jannovak@gmail.com")]
    [InlineData("PRVNI@Firma.cz", "prvni@firma.cz")]
    public void NormalizeGoogleEmail_TreatsGmailVariantsAsSameAccount(string input, string expected)
    {
        Assert.Equal(expected, SyncEngine.NormalizeGoogleEmail(input));
    }

    [Fact]
    public void BindEvidenceToAccount_GmailAliasOfSameAccount_DoesNotUnlink()
    {
        var db = new SyncDatabase(Path.Combine(_tempRoot, "account_alias.db"));
        db.UpsertItem(Record("AF1QipAlias_00000000", "a.jpg", 4, Sha(new byte[] { 1, 2, 3, 4 })));
        SyncEngine.BindEvidenceToAccount(db, "jan.novak@gmail.com");

        Assert.Equal(0, SyncEngine.BindEvidenceToAccount(db, "JanNovak@googlemail.com"));
        Assert.Equal(SyncItemStatus.Downloaded, db.GetByMediaKey("AF1QipAlias_00000000")!.Status);
    }

    // -------------------------------------------------------------------------
    // Test na VM: fotka obnovená z koše se nesmí znovu smazat a má se znovu stáhnout
    // -------------------------------------------------------------------------

    [Fact]
    public void IsReappearedAfterRemoteDelete_RestoredFromTrashIsDownloadedAgain()
    {
        var now = new DateTime(2026, 10, 19, 21, 0, 0);
        var deleted = Record("AF1QipRestored_00000", "a.jpg", 4);
        deleted.Status = SyncItemStatus.DeletedLocalAndRemote;
        deleted.UpdatedAt = now.AddMinutes(-30);
        Assert.True(SyncEngine.IsReappearedAfterRemoteDelete(deleted, now));

        deleted.UpdatedAt = now.AddMinutes(-1); // hned po smazání se ještě nevyhodnocuje
        Assert.False(SyncEngine.IsReappearedAfterRemoteDelete(deleted, now));

        // Nepotvrzené smazání (DeleteUnconfirmed) znamená, že přesun do koše nebyl potvrzen a fotka pravděpodobně
        // vůbec neopustila knihovnu -> její přítomnost na časové ose NENÍ obnovením z koše a nesmí se znovu stahovat.
        var unconfirmed = Record("AF1QipUnconfirmed_00", "b.jpg", 4);
        unconfirmed.Status = SyncItemStatus.SkippedInitial;
        unconfirmed.SkipReason = SkipReason.DeleteUnconfirmed;
        unconfirmed.UpdatedAt = now.AddMinutes(-30);
        Assert.False(SyncEngine.IsReappearedAfterRemoteDelete(unconfirmed, now));

        var baseline = Record("AF1QipBaseline_00000", "", 0);
        baseline.Status = SyncItemStatus.SkippedInitial;
        baseline.SkipReason = SkipReason.Baseline;
        baseline.UpdatedAt = now.AddDays(-3);
        Assert.False(SyncEngine.IsReappearedAfterRemoteDelete(baseline, now));

        var downloaded = Record("AF1QipDownloaded_000", "c.jpg", 4);
        Assert.False(SyncEngine.IsReappearedAfterRemoteDelete(downloaded, now));
    }

    [Theory]
    [InlineData("Přesunout do koše", true)]
    [InlineData("Smazat", true)]
    [InlineData("Rozumím, pokračovat", true)]
    [InlineData("  Rozumím,\u00A0pokračovat  ", true)]
    [InlineData("Got it, continue", true)]
    [InlineData("Move to trash", true)]
    [InlineData("Zrušit", false)]
    [InlineData("Cancel", false)]
    [InlineData("Další informace", false)]
    public void IsTrashDialogConfirmButtonText_MatchesStandardAndPolicyConfirmButtons(string text, bool expected)
    {
        Assert.Equal(expected, GooglePhotosEngine.IsTrashDialogConfirmButtonText(text));
    }

    [Fact]
    public void DeleteUnconfirmedItem_IsNotQueuedForDeletionAgain()
    {
        var (cfg, db, _) = CreateTwoWaySetup("NoRetryAfterClick");
        db.UpsertItem(Record("AF1QipNoRetry_000000", "smazana.jpg", 4, Sha(new byte[] { 1, 2, 3, 4 })));
        db.UpdateStatus("AF1QipNoRetry_000000", SyncItemStatus.SkippedInitial, SkipReason.DeleteUnconfirmed);

        SyncEngine.DetectMissingLocalFilesForTwoWayDelete(cfg, db);

        Assert.Empty(db.GetItemsByStatus(SyncItemStatus.PendingRemoteDelete));
    }

    [Theory]
    [InlineData("Zbývá 30 dnů, než bude položka trvale smazána", true)]   // skutečný popisek z VM
    [InlineData(" / Zbývá 1 den, než bude položka trvale smazána", true)]
    [InlineData("30 days left until this item is permanently deleted", true)]
    [InlineData("Obnovit", true)]
    [InlineData("Přesunout do koše", false)]
    [InlineData("Otevřít informace", false)]
    [InlineData("Další možnosti", false)]
    [InlineData("Obnovíte 3 MB ze svého úložiště účtu Google", false)]
    public void IsTrashIndicatorText_RecognizesTrashDetailLabel(string text, bool expected)
    {
        Assert.Equal(expected, GooglePhotosEngine.IsTrashIndicatorText(text));
    }

    // -------------------------------------------------------------------------
    // Test na VM: přeinstalace se smazanou evidencí nesmí vytvořit duplikáty _1
    // -------------------------------------------------------------------------

    [Fact]
    public void TryAdoptIdenticalExistingFile_ReusesUntrackedIdenticalFile()
    {
        var (_, db, dir) = CreateTwoWaySetup("AdoptExisting");
        var bytes = new byte[] { 5, 6, 7, 8, 9 };
        File.WriteAllBytes(Path.Combine(dir, "IMG1.jpg"), bytes);     // zůstal po odinstalaci
        File.WriteAllBytes(Path.Combine(dir, "IMG1_1.jpg"), bytes);   // právě stažený
        var res = new DownloadResult
        {
            Success = true, OriginalFileName = "IMG1.jpg", LocalFileName = "IMG1_1.jpg",
            FullPath = Path.Combine(dir, "IMG1_1.jpg"), FileSize = bytes.Length, FileHash = Sha(bytes)
        };

        Assert.True(SyncEngine.TryAdoptIdenticalExistingFile(db, dir, res));
        Assert.Equal("IMG1.jpg", res.LocalFileName);
        Assert.False(File.Exists(Path.Combine(dir, "IMG1_1.jpg")));
    }

    [Fact]
    public void TryAdoptIdenticalExistingFile_DifferentContentKeepsBothFiles()
    {
        var (_, db, dir) = CreateTwoWaySetup("AdoptDifferent");
        File.WriteAllBytes(Path.Combine(dir, "IMG2.jpg"), new byte[] { 1, 1, 1, 1, 1 });
        var newBytes = new byte[] { 2, 2, 2, 2, 2 };
        File.WriteAllBytes(Path.Combine(dir, "IMG2_1.jpg"), newBytes);
        var res = new DownloadResult
        {
            Success = true, OriginalFileName = "IMG2.jpg", LocalFileName = "IMG2_1.jpg",
            FullPath = Path.Combine(dir, "IMG2_1.jpg"), FileSize = newBytes.Length, FileHash = Sha(newBytes)
        };

        Assert.False(SyncEngine.TryAdoptIdenticalExistingFile(db, dir, res));
        Assert.True(File.Exists(Path.Combine(dir, "IMG2.jpg")));
        Assert.True(File.Exists(Path.Combine(dir, "IMG2_1.jpg")));
    }

    [Fact]
    public void TryAdoptIdenticalExistingFile_FileTrackedByOtherRecordIsNotTaken()
    {
        var (_, db, dir) = CreateTwoWaySetup("AdoptTracked");
        var bytes = new byte[] { 3, 3, 3 };
        File.WriteAllBytes(Path.Combine(dir, "IMG3.jpg"), bytes);
        File.WriteAllBytes(Path.Combine(dir, "IMG3_1.jpg"), bytes);
        db.UpsertItem(Record("AF1QipOther_00000000", "IMG3.jpg", 3, Sha(bytes)));
        var res = new DownloadResult
        {
            Success = true, OriginalFileName = "IMG3.jpg", LocalFileName = "IMG3_1.jpg",
            FullPath = Path.Combine(dir, "IMG3_1.jpg"), FileSize = bytes.Length, FileHash = Sha(bytes)
        };

        Assert.False(SyncEngine.TryAdoptIdenticalExistingFile(db, dir, res));
        Assert.Equal("IMG3_1.jpg", res.LocalFileName);
    }

    [Fact]
    public void CollapseDuplicateDownloads_MovesRecordToOriginalAndDeletesCopy_KeepsBurstShots()
    {
        var (_, db, dir) = CreateTwoWaySetup("Collapse");
        var photo = new byte[] { 9, 8, 7, 6 };
        File.WriteAllBytes(Path.Combine(dir, "A.jpg"), photo);        // neevidovaný původní soubor
        File.WriteAllBytes(Path.Combine(dir, "A_1.jpg"), photo);      // evidovaný duplikát
        db.UpsertItem(Record("AF1QipDup_0000000000", "A_1.jpg", 4, Sha(photo)));

        var burst1 = new byte[] { 1, 2, 3, 4 };
        var burst2 = new byte[] { 4, 3, 2, 1 };
        File.WriteAllBytes(Path.Combine(dir, "B.jpg"), burst1);
        File.WriteAllBytes(Path.Combine(dir, "B_01.jpg"), burst2);    // jiný sériový snímek
        db.UpsertItem(Record("AF1QipBurst_00000000", "B_01.jpg", 4, Sha(burst2)));

        Assert.Equal(1, SyncEngine.CollapseDuplicateDownloads(db, dir));
        Assert.Equal("A.jpg", db.GetByMediaKey("AF1QipDup_0000000000")!.LocalFileName);
        Assert.False(File.Exists(Path.Combine(dir, "A_1.jpg")));
        Assert.True(File.Exists(Path.Combine(dir, "B_01.jpg")));
        Assert.Equal("B_01.jpg", db.GetByMediaKey("AF1QipBurst_00000000")!.LocalFileName);
    }

    [Fact]
    public void MoveRemainingFolderContent_MovesUntrackedFilesAndSubfolders_KeepsMarkerAndExisting()
    {
        var oldDir = Path.Combine(_tempRoot, "MoveOld");
        var newDir = Path.Combine(_tempRoot, "MoveNew");
        Directory.CreateDirectory(Path.Combine(oldDir, "sub"));
        Directory.CreateDirectory(newDir);
        File.WriteAllText(Path.Combine(oldDir, "neevidovana.jpg"), "a");
        File.WriteAllText(Path.Combine(oldDir, "sub", "v_podslozce.jpg"), "b");
        File.WriteAllText(Path.Combine(oldDir, AppConfig.FolderMarkerFileName), "id");
        File.WriteAllText(Path.Combine(oldDir, "kolize.jpg"), "old");
        File.WriteAllText(Path.Combine(newDir, "kolize.jpg"), "new");

        int moved = GPhotosSync.Forms.SettingsForm.MoveRemainingFolderContent(oldDir, newDir);

        Assert.Equal(2, moved);
        Assert.True(File.Exists(Path.Combine(newDir, "neevidovana.jpg")));
        Assert.True(File.Exists(Path.Combine(newDir, "sub", "v_podslozce.jpg")));
        Assert.True(File.Exists(Path.Combine(oldDir, AppConfig.FolderMarkerFileName)));
        Assert.Equal("new", File.ReadAllText(Path.Combine(newDir, "kolize.jpg")));
        Assert.True(File.Exists(Path.Combine(oldDir, "kolize.jpg")));
    }

    [Theory]
    [InlineData(@"C:\Fotky", @"C:\Fotky\Nove", true)]
    [InlineData(@"C:\Fotky\Nove", @"C:\Fotky", true)]
    [InlineData(@"C:\Fotky", @"D:\Fotky", false)]
    [InlineData(@"C:\Fotky", @"C:\Fotky2", false)]
    public void FoldersAreNested_DetectsParentChild(string a, string b, bool expected)
    {
        Assert.Equal(expected, GPhotosSync.Forms.SettingsForm.FoldersAreNested(a, b));
    }

    // -------------------------------------------------------------------------
    // Trvalé přihlášení a tichá obnova relace Google Photos (OSID -> SID)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("https://accounts.google.com/ServiceLogin?service=lh2&passive=true", 0, true)]
    [InlineData("https://accounts.google.com/v3/signin/identifier", 3, true)]
    [InlineData("https://accounts.google.com/v3/signin/identifier", 4, false)]
    [InlineData("https://photos.google.com/about/", 0, false)]
    [InlineData("https://photos.google.com/", 0, false)]
    public void ShouldKeepWaitingForAuthRedirect_WaitsOnAccountsGoogleComUntilMaxAttempts(string url, int attempt, bool expected)
    {
        Assert.Equal(expected, GooglePhotosEngine.ShouldKeepWaitingForAuthRedirect(url, attempt, maxRedirectWaitAttempts: 4));
    }

    [Theory]
    [InlineData("Jan Novák\njan.novak@gmail.com\nOdhlášeno", true)]
    [InlineData("Jan Novak\njan.novak@gmail.com\nSigned out", true)]
    [InlineData("Relace vypršela – jan.novak@gmail.com", true)]
    [InlineData("Verify it's you – jan.novak@gmail.com", true)]
    [InlineData("Jan Novák\njan.novak@gmail.com", false)]
    public void IsSignedOutAccountTileText_DetectsSignedOutOrExpiredTiles(string tileText, bool expected)
    {
        Assert.Equal(expected, GooglePhotosEngine.IsSignedOutAccountTileText(tileText));
    }

    [Fact]
    public void SelectSignedInAccountFromChooser_PicksOnlySignedInMatchingExpectedEmail()
    {
        var candidates = new List<(string Email, string TileText)>
        {
            ("druhy@gmail.com", "Druhý Účet\ndruhy@gmail.com"),
            ("jan.novak@gmail.com", "Jan Novák\njan.novak@gmail.com")
        };

        // Shoda i přes tečky a @googlemail.com variantu
        var picked = GooglePhotosEngine.SelectSignedInAccountFromChooser(candidates, "JanNovak@googlemail.com");
        Assert.Equal("jan.novak@gmail.com", picked);

        // Pokud očekávaný účet v seznamu není, nikdy nevybere cizí účet
        Assert.Null(GooglePhotosEngine.SelectSignedInAccountFromChooser(candidates, "treti@gmail.com"));

        // Pokud není zadán očekávaný účet a v seznamu je více účtů, nevybere žádný
        Assert.Null(GooglePhotosEngine.SelectSignedInAccountFromChooser(candidates, expectedEmail: null));
    }

    [Fact]
    public void SelectSignedInAccountFromChooser_NeverSelectsSignedOutAccount()
    {
        var signedOutCandidates = new List<(string Email, string TileText)>
        {
            ("jan.novak@gmail.com", "Jan Novák\njan.novak@gmail.com\nOdhlášeno")
        };

        Assert.Null(GooglePhotosEngine.SelectSignedInAccountFromChooser(signedOutCandidates, "jan.novak@gmail.com"));
        Assert.Null(GooglePhotosEngine.SelectSignedInAccountFromChooser(signedOutCandidates, expectedEmail: null));

        var singleSignedIn = new List<(string Email, string TileText)>
        {
            ("jan.novak@gmail.com", "Jan Novák\njan.novak@gmail.com")
        };

        Assert.Equal("jan.novak@gmail.com", GooglePhotosEngine.SelectSignedInAccountFromChooser(singleSignedIn, expectedEmail: null));
    }

    [Fact]
    public void FormatCookieExpirySummary_SortsBySoonestExpiryAndDeduplicates()
    {
        var cookies = new List<(string Name, string Domain, DateTime Expires, bool IsSession)>
        {
            ("SID", ".google.com", new DateTime(2027, 11, 1, 10, 0, 0), false),
            ("OSID", "photos.google.com", new DateTime(2026, 11, 8, 10, 53, 0), false),
            ("SID", ".google.com", new DateTime(2027, 11, 1, 10, 0, 0), false),
            ("TMP", "accounts.google.com", default, true)
        };

        Assert.Equal(
            "TMP@accounts.google.com=relace, OSID@photos.google.com=2026-11-08 10:53, SID@.google.com=2027-11-01 10:00",
            GooglePhotosEngine.FormatCookieExpirySummary(cookies));
        Assert.Equal("žádné", GooglePhotosEngine.FormatCookieExpirySummary(Array.Empty<(string, string, DateTime, bool)>()));
    }

    [Theory]
    [InlineData("https://accounts.google.com/v3/signin/identifier?Email=a%40b.cz&x=1", "https://accounts.google.com/v3/signin/identifier")]
    [InlineData("https://photos.google.com/about#x", "https://photos.google.com/about")]
    [InlineData(null, "")]
    public void StripUrlQuery_RemovesQueryAndFragment(string? url, string expected)
    {
        Assert.Equal(expected, GooglePhotosEngine.StripUrlQuery(url));
    }

    [Fact]
    public void EnsureEdgeDownloadPopupDisabled_CreatesAndPreservesPreferences()
    {
        var profileDir = Path.Combine(_tempRoot, "edge_prefs_test");
        var defaultDir = Path.Combine(profileDir, "Default");
        Directory.CreateDirectory(defaultDir);
        var prefsPath = Path.Combine(defaultDir, "Preferences");

        File.WriteAllText(prefsPath, """{"browser":{"window_placement":{"left":10}},"custom_key":"keep"}""");

        EdgeCdpBrowser.EnsureEdgeDownloadPopupDisabled(profileDir);

        using var doc = JsonDocument.Parse(File.ReadAllText(prefsPath));
        Assert.Equal("keep", doc.RootElement.GetProperty("custom_key").GetString());
        Assert.Equal(10, doc.RootElement.GetProperty("browser").GetProperty("window_placement").GetProperty("left").GetInt32());
        Assert.False(doc.RootElement.GetProperty("browser").GetProperty("show_hub_popup_on_download_start").GetBoolean());
    }

    [Fact]
    public void ShouldSkipMissingTrashButton_SkipsAfterThreeConsecutiveAttemptsAndResets()
    {
        var attempts = new Dictionary<string, int>(StringComparer.Ordinal);
        const string key = "AF1QipCollage_0001";

        Assert.False(SyncEngine.ShouldSkipMissingTrashButton(attempts, key, TrashOutcome.NoTrashButton));
        Assert.Equal(1, attempts[key]);
        Assert.False(SyncEngine.ShouldSkipMissingTrashButton(attempts, key, TrashOutcome.NoTrashButton));
        Assert.Equal(2, attempts[key]);
        Assert.True(SyncEngine.ShouldSkipMissingTrashButton(attempts, key, TrashOutcome.NoTrashButton));
        Assert.DoesNotContain(key, attempts.Keys);

        // Přechodná jiná chyba nebo úspěch počitadlo vynuluje
        Assert.False(SyncEngine.ShouldSkipMissingTrashButton(attempts, key, TrashOutcome.NoTrashButton));
        Assert.False(SyncEngine.ShouldSkipMissingTrashButton(attempts, key, TrashOutcome.NotAttempted));
        Assert.DoesNotContain(key, attempts.Keys);
        Assert.False(SyncEngine.ShouldSkipMissingTrashButton(attempts, key, TrashOutcome.NoTrashButton));
        Assert.Equal(1, attempts[key]);
    }

    [Fact]
    public void TrashUnavailableItem_IsNotQueuedForDeletionOrReappeared()
    {
        var (cfg, db, _) = CreateTwoWaySetup("TrashUnavailable");
        var rec = Record("AF1QipNoTrash_000000", "kolaz.jpg", 4, Sha(new byte[] { 1, 2, 3, 4 }));
        db.UpsertItem(rec);
        db.UpdateStatus(rec.MediaKey, SyncItemStatus.SkippedInitial, SkipReason.TrashUnavailable);

        SyncEngine.DetectMissingLocalFilesForTwoWayDelete(cfg, db);
        Assert.Empty(db.GetItemsByStatus(SyncItemStatus.PendingRemoteDelete));

        var saved = db.GetByMediaKey(rec.MediaKey)!;
        saved.UpdatedAt = DateTime.UtcNow.AddHours(-1);
        Assert.False(SyncEngine.IsReappearedAfterRemoteDelete(saved, DateTime.UtcNow));
    }

    [Theory]
    [InlineData(@"""C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"" --user-data-dir=""C:\Users\Zdena\AppData\Local\GPhotosSync\EdgeProfile"" --remote-debugging-port=9222", @"C:\Users\Zdena\AppData\Local\GPhotosSync\EdgeProfile", true)]
    [InlineData(@"msedge.exe --user-data-dir=C:\Users\Zdena\AppData\Local\GPhotosSync\EdgeProfile\ --type=renderer", @"C:\Users\Zdena\AppData\Local\GPhotosSync\EdgeProfile", true)]
    [InlineData(@"msedge.exe --user-data-dir=""C:/Users/Zdena/AppData/Local/GPhotosSync/EdgeProfile"" about:blank", @"C:\Users\Zdena\AppData\Local\GPhotosSync\EdgeProfile", true)]
    [InlineData(@"msedge.exe --user-data-dir=""C:\Users\Zdena\AppData\Local\GPhotosSync\EdgeProfile2""", @"C:\Users\Zdena\AppData\Local\GPhotosSync\EdgeProfile", false)]
    [InlineData(@"msedge.exe --user-data-dir=""C:\Users\Zdena\AppData\Local\GPhotosSync\EdgeProfile\Default""", @"C:\Users\Zdena\AppData\Local\GPhotosSync\EdgeProfile", false)]
    [InlineData(@"msedge.exe --user-data-dir=""C:\Users\Zdena\AppData\Local\GPhotosTest_Edge_Normal""", @"C:\Users\Zdena\AppData\Local\GPhotosSync\EdgeProfile", false)]
    [InlineData(@"msedge.exe --user-data-dir=""C:\Users\Zdena\AppData\Local\Microsoft\Edge\User Data""", @"C:\Users\Zdena\AppData\Local\GPhotosSync\EdgeProfile", false)]
    [InlineData(@"""C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"" https://photos.google.com", @"C:\Users\Zdena\AppData\Local\GPhotosSync\EdgeProfile", false)]
    [InlineData(@"msedge.exe --something-user-data-dir=""C:\Users\Zdena\AppData\Local\GPhotosSync\EdgeProfile""", @"C:\Users\Zdena\AppData\Local\GPhotosSync\EdgeProfile", false)]
    [InlineData(null, @"C:\Users\Zdena\AppData\Local\GPhotosSync\EdgeProfile", false)]
    public void CommandLineUsesProfileDirectory_MatchesOnlyExactProfile(string? commandLine, string profileDir, bool expected)
    {
        Assert.Equal(expected, GPhotosSync.Installer.Program.CommandLineUsesProfileDirectory(commandLine, profileDir));
    }
}
