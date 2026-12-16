using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using AIBlogGarden.Models;
using AIBlogGarden.Services;
using Xunit;

namespace AIBlogGarden.Tests;

public sealed class CoreWorkflowTests : IDisposable
{
    private readonly string _rootTempDir = Path.Combine(Path.GetTempPath(), $"AIBlogGardenTests_{Guid.NewGuid():N}");

    public CoreWorkflowTests()
    {
        Directory.CreateDirectory(_rootTempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_rootTempDir))
            {
                Directory.Delete(_rootTempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup failures
        }
    }

    [Fact]
    public void PortableWorkspace_SurvivesFolderMove_WithNoBrokenPaths()
    {
        var folderA = Path.Combine(_rootTempDir, "AppLocationA");
        var folderB = Path.Combine(_rootTempDir, "MovedLocationB");

        var pathsA = new PortablePathService(folderA);
        var mdA = new ArticleMarkdownService(pathsA);
        var repoA = new WorkspaceRepository(pathsA, mdA);

        var sourceImg = Path.Combine(_rootTempDir, "char_sheet.png");
        File.WriteAllBytes(sourceImg, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        var refAsset = repoA.ImportReferenceAsset(sourceImg, "主人公ミカ", ReferenceAssetCategory.CharacterSheet, "三面図", "茶色ボブヘア");
        repoA.SaveReferenceAssets([refAsset]);

        var series = new SeriesProject
        {
            Title = "黒猫カフェ日記",
            WorldSetting = "雨の多い港町の小さな猫カフェ",
            DefaultReferenceAssetIds = [refAsset.Id]
        };
        repoA.SaveSeries(series);

        var article = new BlogArticle
        {
            Title = "第1話 黒猫との出会い",
            SeriesId = series.Id,
            EpisodeNumber = 1,
            BodyMarkdown = "## はじめに\n雨の日だった。\n\n{{ILLUSTRATION:ill-01}}\n\n黒猫が膝に乗った。"
        };
        var slot = new IllustrationSlot
        {
            Id = "ill-01",
            Order = 1,
            Title = "黒猫とコーヒー",
            Caption = "膝の上のクロ",
            Prompt = "温かみのある水彩風イラスト"
        };
        article.Illustrations.Add(slot);
        repoA.SaveArticle(article, series);
        repoA.ImportLocalImageForSlot(article, slot, sourceImg);
        repoA.SaveArticle(article, series, exportStandaloneFiles: true);

        Directory.Move(folderA, folderB);

        var pathsB = new PortablePathService(folderB);
        var mdB = new ArticleMarkdownService(pathsB);
        var repoB = new WorkspaceRepository(pathsB, mdB);

        var loadedAssets = repoB.LoadReferenceAssets();
        Assert.Single(loadedAssets);
        var resolvedAssetPath = pathsB.ResolveDataRelativePath(loadedAssets[0].RelativeImagePath);
        Assert.True(File.Exists(resolvedAssetPath));
        Assert.StartsWith(folderB, resolvedAssetPath, StringComparison.OrdinalIgnoreCase);

        var loadedSeries = repoB.LoadAllSeries();
        Assert.Single(loadedSeries);
        Assert.Equal("黒猫カフェ日記", loadedSeries[0].Title);

        var loadedArticles = repoB.LoadAllArticles();
        Assert.Single(loadedArticles);
        var loadedArt = loadedArticles[0];
        var loadedSlot = Assert.Single(loadedArt.Illustrations);
        Assert.NotNull(loadedSlot.SelectedImageRelativePath);
        var resolvedIllPath = pathsB.ResolveArticleRelativePath(loadedArt.FolderName, loadedSlot.SelectedImageRelativePath!);
        Assert.True(File.Exists(resolvedIllPath));

        var articleMdPath = Path.Combine(pathsB.GetArticleDirectory(loadedArt.FolderName), "article.md");
        var mdContent = File.ReadAllText(articleMdPath);
        Assert.Contains("![膝の上のクロ](images/", mdContent);
        Assert.DoesNotContain(folderA, mdContent, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PortablePathService_BlocksPathTraversal_AndCreatesIsolatedCliWorkspace()
    {
        var paths = new PortablePathService(Path.Combine(_rootTempDir, "TraversalTest"));
        Assert.Throws<InvalidOperationException>(() => paths.ResolveDataRelativePath("../../windows/system.ini"));

        var jobDir = paths.CreateIsolatedCliJobDirectory("text");
        Assert.True(Directory.Exists(jobDir));
        Assert.StartsWith(paths.CliWorkspaceDirectory, jobDir, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DpapiSecretStore_EncryptsAtRest_AndSurvivesFolderMove()
    {
        var dir1 = Path.Combine(_rootTempDir, "SecDir1");
        var dir2 = Path.Combine(_rootTempDir, "SecDir2");
        Directory.CreateDirectory(dir1);

        var secretsPath1 = Path.Combine(dir1, "secrets.dat");
        var store1 = new DpapiSecretStore(secretsPath1);
        const string fakeKey = "AIzaSyTestSecretKeyValue123456789";

        store1.SetSecret(SecretKeys.GeminiApiKey, fakeKey);
        Assert.True(File.Exists(secretsPath1));

        var rawText = Encoding.UTF8.GetString(File.ReadAllBytes(secretsPath1));
        Assert.DoesNotContain(fakeKey, rawText, StringComparison.Ordinal);

        Directory.Move(dir1, dir2);
        var store2 = new DpapiSecretStore(Path.Combine(dir2, "secrets.dat"));
        Assert.Equal(fakeKey, store2.GetSecret(SecretKeys.GeminiApiKey));

        store2.RemoveSecret(SecretKeys.GeminiApiKey);
        Assert.False(store2.HasSecret(SecretKeys.GeminiApiKey));
    }

    [Fact]
    public void ArticleMarkdownService_InsertsMarkers_RendersHtml_AndSplitsNoteBlocks()
    {
        var paths = new PortablePathService(Path.Combine(_rootTempDir, "MdTest"));
        var mdService = new ArticleMarkdownService(paths);
        var repo = new WorkspaceRepository(paths, mdService);

        var body = "## 第一章\n本文パート1です。\n\n## 第二章\n本文パート2です。";
        var withMarker = ArticleMarkdownService.InsertMarkerInMarkdown(body, "ill-01", "第一章");
        Assert.Contains("{{ILLUSTRATION:ill-01}}", withMarker);

        var article = new BlogArticle
        {
            Title = "テスト記事",
            BodyMarkdown = withMarker,
            Illustrations =
            [
                new IllustrationSlot
                {
                    Id = "ill-01",
                    Order = 1,
                    Title = "挿絵1",
                    Caption = "カフェの風景"
                }
            ]
        };
        repo.SaveArticle(article);

        var imgSource = Path.Combine(_rootTempDir, "sample.png");
        File.WriteAllBytes(imgSource, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        repo.ImportLocalImageForSlot(article, article.Illustrations[0], imgSource);

        var blocks = mdService.BuildNoteContentBlocks(article);
        Assert.Equal(3, blocks.Count);
        Assert.Equal(NoteContentBlockKind.MarkdownText, blocks[0].Kind);
        Assert.Contains("本文パート1", blocks[0].Text);
        Assert.Equal(NoteContentBlockKind.Image, blocks[1].Kind);
        Assert.True(File.Exists(blocks[1].AbsoluteImagePath));
        Assert.Equal(NoteContentBlockKind.MarkdownText, blocks[2].Kind);
        Assert.Contains("本文パート2", blocks[2].Text);

        var html = mdService.BuildPreviewHtml(article, null, embedImagesAsDataUri: true);
        Assert.Contains("data:image/png;base64,", html);
        Assert.Contains("カフェの風景", html);
    }

    [Fact]
    public void AntigravityCliRunner_ParsesStreamJson_AndStructuredOutput()
    {
        var ndjson = """
{"event":"init","conversation_id":"conv-1","init":{"cwd":"C:\\work","permission_mode":"request-review"}}
{"event":"step_update","step_update":{"conversation_id":"conv-1","step_index":0,"state":"DONE","step_type":"agent_response","text_delta":"{\"title\":\"テスト\"}"}}
{"event":"result","result":{"conversation_id":"conv-1","status":"SUCCESS","response":"{\"title\":\"テスト\",\"bodyMarkdown\":\"本文\",\"summary\":\"要約\",\"keyEvents\":\"\",\"tags\":[\"日記\"]}","structured_output":{"title":"テスト","bodyMarkdown":"本文","summary":"要約","keyEvents":"","tags":["日記"]},"duration_seconds":2.5,"num_turns":1,"usage":{"total_tokens":120}}}
""";
        var res = AntigravityCliRunner.ParseHeadlessOutput(ndjson, string.Empty, 0);
        Assert.True(res.Success);
        Assert.Equal("SUCCESS", res.Status);
        Assert.Equal("conv-1", res.ConversationId);
        Assert.Equal(120, res.TotalTokens);
        Assert.NotNull(res.StructuredOutputJson);

        var parsed = AiTextService.ParseDraftResult(res.StructuredOutputJson!);
        Assert.Equal("テスト", parsed.Title);
        Assert.Equal("本文", parsed.BodyMarkdown);
        Assert.Contains("日記", parsed.Tags);
    }

    [Fact]
    public void AntigravityCliRunner_DetectsAuthAndQuotaErrors_WithoutSwitchingToApi()
    {
        var errJson = """
{"event":"result","result":{"conversation_id":"","status":"ERROR","response":"","error":"authentication required: please run agy login","duration_seconds":0,"num_turns":0}}
""";
        var res = AntigravityCliRunner.ParseHeadlessOutput(errJson, string.Empty, 1);
        Assert.False(res.Success);
        Assert.Contains("agy login", res.ErrorMessage);
        Assert.Contains("無断で従量課金API", res.ErrorMessage);
    }

    [Fact]
    public async Task SubscriptionMode_NeverSilentlyFallsBackToPayAsYouGoApi()
    {
        var paths = new PortablePathService(Path.Combine(_rootTempDir, "NoFallbackTest"));
        var secrets = new DpapiSecretStore(paths.SecretsFilePath);
        // Even if an API key is stored in the vault, subscription CLI mode MUST NEVER call HTTP API on CLI failure!
        secrets.SetSecret(SecretKeys.GeminiApiKey, "AIzaFakeKeyShouldNeverBeCalled");
        secrets.SetSecret(SecretKeys.NanoBananaApiKey, "AIzaFakeKeyShouldNeverBeCalled");

        var tracker = new CountingFailHttpHandler();
        using var httpClient = new HttpClient(tracker);
        var runner = new AntigravityCliRunner(paths);

        var settings = new AppSettings
        {
            TextAiProvider = TextAiProviderKind.AntigravityCli,
            ImageAiProvider = ImageAiProviderKind.AntigravityCliNanoBanana,
            AntigravityCliExecutable = Path.Combine(_rootTempDir, "nonexistent_agy.exe")
        };

        // 1. Text AI must fail without making any HTTP API call
        var textSvc = new AiTextService(runner, secrets, httpClient);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            textSvc.DraftArticleAsync(new ArticleDraftRequest { RoughIdea = "テスト" }, settings));
        Assert.Contains("従量課金API", ex.Message);
        Assert.Equal(0, tracker.CallCount);

        // 2. Image AI must fail without making any HTTP API call
        var imgSvc = new NanoBananaImageService(paths, runner, secrets, httpClient);
        var articleDir = paths.GetArticleDirectory("no_fallback_article");
        Directory.CreateDirectory(articleDir);
        var slot = new IllustrationSlot
        {
            Id = "ill-01",
            Prompt = "テストイラスト",
            ApprovedAt = DateTimeOffset.Now,
            Status = IllustrationStatus.Approved
        };
        var imgRes = await imgSvc.GenerateAsync(new IllustrationGenerationRequest
        {
            Slot = slot,
            ArticleFolderAbsolutePath = articleDir
        }, settings);
        Assert.False(imgRes.Success);
        Assert.Contains("従量課金API", imgRes.ErrorDetail);
        Assert.Equal(0, tracker.CallCount);
    }

    [Fact]
    public void AiTextService_BuildDraftPrompt_IncludesSeriesWorldCharactersAndPastEpisodes()
    {
        var series = new SeriesProject
        {
            Title = "星降る町の珈琲店",
            WorldSetting = "夜だけ開く不思議な喫茶店が舞台",
            StyleGuide = "落ち着いた一人称エッセイ調",
            Characters =
            [
                new CharacterProfile
                {
                    Name = "マスター・シオン",
                    Role = "店主",
                    PersonalityAndSpeech = "穏やかで丁寧な口調",
                    VisualAppearance = "銀髪に黒いエプロン"
                }
            ]
        };

        var prevEpisode = new BlogArticle
        {
            EpisodeNumber = 1,
            Title = "最初の常連客",
            Summary = "迷い込んだ旅人に特製ブレンドを出した。",
            KeyEvents = "旅人が古い懐中時計を忘れていった"
        };

        var prompt = AiTextService.BuildDraftPrompt(new ArticleDraftRequest
        {
            RoughIdea = "第2話、懐中時計を取りに旅人が再訪する話",
            Series = series,
            EpisodeNumber = 2,
            PreviousEpisodes = [prevEpisode]
        });

        Assert.Contains("星降る町の珈琲店", prompt);
        Assert.Contains("夜だけ開く不思議な喫茶店が舞台", prompt);
        Assert.Contains("マスター・シオン", prompt);
        Assert.Contains("旅人が古い懐中時計を忘れていった", prompt);
        Assert.Contains("第2話", prompt);
    }

    [Fact]
    public async Task NanoBananaImageService_RequiresApprovalGate_AndGeneratesOfflinePlaceholder()
    {
        var paths = new PortablePathService(Path.Combine(_rootTempDir, "NbTest"));
        var secrets = new DpapiSecretStore(paths.SecretsFilePath);
        var svc = new NanoBananaImageService(paths, new AntigravityCliRunner(paths), secrets);

        var articleDir = paths.GetArticleDirectory("test_article");
        Directory.CreateDirectory(articleDir);

        var slot = new IllustrationSlot
        {
            Id = "ill-01",
            Title = "承認テスト",
            Prompt = "青空と図書館のイラスト",
            AspectRatio = "16:9",
            Status = IllustrationStatus.Proposed
        };

        var settings = new AppSettings { ImageAiProvider = ImageAiProviderKind.OfflinePlaceholder };

        var denied = await svc.GenerateAsync(new IllustrationGenerationRequest
        {
            Slot = slot,
            ArticleFolderAbsolutePath = articleDir
        }, settings);
        Assert.False(denied.Success);
        Assert.Contains("承認", denied.ErrorDetail);

        slot.ApprovedAt = DateTimeOffset.Now;
        slot.Status = IllustrationStatus.Approved;

        IllustrationGenerationResult? result = null;
        Exception? threadEx = null;
        var staThread = new Thread(() =>
        {
            try
            {
                result = svc.GenerateAsync(new IllustrationGenerationRequest
                {
                    Slot = slot,
                    ArticleFolderAbsolutePath = articleDir
                }, settings).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
        });
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join();

        Assert.Null(threadEx);
        Assert.NotNull(result);
        Assert.True(result!.Success, result.ErrorDetail);
        Assert.NotNull(result.AbsoluteImagePath);
        Assert.True(File.Exists(result.AbsoluteImagePath));
        Assert.StartsWith("images/", result.RelativeImagePath);
    }

    [Fact]
    public void ReadOnlyProbeMode_NeverWritesData_AndDetectsCorruptSettings()
    {
        var probeRoot = Path.Combine(_rootTempDir, "probe-readonly");
        Directory.CreateDirectory(probeRoot);

        // Fresh folder in readOnly probe mode must not create data/
        var paths = new PortablePathService(probeRoot, readOnly: true);
        var repo = new WorkspaceRepository(paths, new ArticleMarkdownService(paths));
        _ = repo.LoadSettings(readOnly: true);
        _ = repo.LoadAllSeries(readOnly: true);
        _ = repo.LoadAllArticles(readOnly: true);
        Assert.False(Directory.Exists(paths.DataDirectory));

        // Corrupt settings.json must throw in readOnly probe mode so updater aborts & rolls back
        Directory.CreateDirectory(paths.ConfigDirectory);
        File.WriteAllText(paths.SettingsFilePath, "{invalid-json");
        Assert.ThrowsAny<Exception>(() => repo.LoadSettings(readOnly: true));
    }

    [Fact]
    public void UpdateCopiedIllustrationCaption_UpdatesReplacesAndClearsWithoutTouchingClipboard()
    {
        var paths = new PortablePathService(Path.Combine(_rootTempDir, "CaptionTest"));
        var vm = new AIBlogGarden.ViewModels.MainViewModel(paths);

        var slot1 = new AIBlogGarden.ViewModels.IllustrationSlotViewModel(
            new IllustrationSlot { Id = "ill-01", Title = "1枚目", Caption = "雨の日の黒猫" },
            "sample",
            paths);
        var slot2 = new AIBlogGarden.ViewModels.IllustrationSlotViewModel(
            new IllustrationSlot { Id = "ill-02", Title = "2枚目", Caption = "温かいコーヒーと読書" },
            "sample",
            paths);
        var slotEmpty = new AIBlogGarden.ViewModels.IllustrationSlotViewModel(
            new IllustrationSlot { Id = "ill-03", Title = "3枚目", Caption = "   " },
            "sample",
            paths);

        vm.UpdateCopiedIllustrationCaption(slot1);
        Assert.Equal("雨の日の黒猫", vm.SelectedCopiedIllustrationCaption);

        vm.UpdateCopiedIllustrationCaption(slot2);
        Assert.Equal("温かいコーヒーと読書", vm.SelectedCopiedIllustrationCaption);

        vm.UpdateCopiedIllustrationCaption(slotEmpty);
        Assert.Equal(string.Empty, vm.SelectedCopiedIllustrationCaption);
    }

    private sealed class CountingFailHttpHandler : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        }
    }
}
