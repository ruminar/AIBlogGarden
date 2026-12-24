using System.Text.RegularExpressions;
using AIBlogGarden.Models;

namespace AIBlogGarden.Services;

/// <summary>
/// Two-stage duplicate content warning service (fast local N-gram/tag scoring + selective AI semantic check).
/// Invoked strictly at user publishing decision points (immediate publish, scheduling, re-scheduling).
/// Distinguishes topic overlap (follow-ups, version upgrades, continuing analysis, new solutions,
/// different series episodes) from actual article content duplication, and compares against both
/// published records and other active scheduled jobs.
/// </summary>
public sealed partial class DuplicateCheckService
{
    private readonly ITextAiService _textAiService;

    public DuplicateCheckService(ITextAiService textAiService)
    {
        _textAiService = textAiService;
    }

    public async Task<DuplicateCheckResult> CheckAsync(
        BlogArticle targetArticle,
        IReadOnlyList<PublishedArticleRecord> publishedRecords,
        IReadOnlyList<ScheduledPublishJob> scheduledJobs,
        AppSettings settings,
        CancellationToken ct = default)
    {
        if (settings.DuplicateCheckMode == DuplicateCheckMode.Disabled)
        {
            return new DuplicateCheckResult
            {
                AiSkippedAsUnnecessary = true,
                Summary = "重複チェックは無効に設定されています。"
            };
        }

        var candidates = BuildCandidates(targetArticle, publishedRecords, scheduledJobs);
        if (candidates.Count == 0)
        {
            return new DuplicateCheckResult
            {
                AiSkippedAsUnnecessary = true,
                Summary = "比較対象となる投稿済み記事・他の予約済み記事はありません。"
            };
        }

        var thresholds = GetThresholds(settings.DuplicateCheckSensitivity);
        var targetTitle = (targetArticle.Title ?? string.Empty).Trim();
        var targetSummary = BuildComparableExcerpt(targetArticle);
        var targetTags = PublishedArticleRecord.NormalizeTags(targetArticle.Tags);

        var scored = new List<ScoredCandidate>(candidates.Count);
        foreach (var cand in candidates)
        {
            var titleScore = ComputeCharNgramCosine(targetTitle, cand.Title);
            var summaryScore = ComputeCharNgramCosine(targetSummary, cand.Summary);
            var tagOverlapCount = CountSharedTags(targetTags, cand.Tags);
            var tagJaccard = ComputeTagJaccard(targetTags, cand.Tags);

            double rawScore;
            if (string.IsNullOrWhiteSpace(targetSummary) || string.IsNullOrWhiteSpace(cand.Summary))
            {
                rawScore = (titleScore * 0.75) + (tagJaccard * 0.25);
            }
            else
            {
                rawScore = (titleScore * 0.45) + (summaryScore * 0.40) + (tagJaccard * 0.15);
            }

            var progressionHint = DetectNonDuplicateProgressionHint(
                targetTitle,
                targetSummary,
                targetArticle.SeriesId,
                cand.Title,
                cand.Summary,
                cand.SeriesId);

            // Reduce local score when clear version-upgrade / follow-up / different-episode cues exist
            // so topic continuity alone is not falsely treated as content duplication.
            var adjustedScore = progressionHint is not null ? rawScore * 0.65 : rawScore;

            scored.Add(new ScoredCandidate(
                cand,
                rawScore,
                adjustedScore,
                titleScore,
                summaryScore,
                tagOverlapCount,
                progressionHint));
        }

        var ordered = scored
            .OrderByDescending(s => s.AdjustedScore)
            .ThenByDescending(s => s.RawScore)
            .ToList();

        var top = ordered[0];

        // Short-circuit 1: clearly unrelated -> zero AI calls
        var aiCandidates = ordered
            .Where(s => s.AdjustedScore >= thresholds.AiCandidateFloor ||
                        (s.RawScore >= thresholds.AiCandidateFloor && s.TagOverlapCount >= 2 && s.ProgressionHint is null))
            .Take(8)
            .ToList();

        if (aiCandidates.Count == 0)
        {
            return new DuplicateCheckResult
            {
                UsedAi = false,
                AiSkippedAsUnnecessary = true,
                Summary = "内容が重複する投稿済み記事・予約済み記事は見つかりませんでした（ローカル判定で候補なしのためAI呼び出し省略）。"
            };
        }

        // Short-circuit 2: unambiguous near-identical match without progression/version-upgrade cues -> zero AI calls
        var obviousMatches = aiCandidates
            .Where(s => s.ProgressionHint is null &&
                        (s.AdjustedScore >= 0.85 ||
                         (s.TitleScore >= 0.95 && (string.IsNullOrWhiteSpace(s.Candidate.Summary) || s.SummaryScore >= 0.60))))
            .ToList();

        if (settings.DuplicateCheckMode == DuplicateCheckMode.LocalOnly ||
            (obviousMatches.Count > 0 && obviousMatches.Count == aiCandidates.Count))
        {
            var localMatches = BuildLocalOnlyMatches(aiCandidates, thresholds);
            return new DuplicateCheckResult
            {
                UsedAi = false,
                AiSkippedAsUnnecessary = true,
                Matches = localMatches,
                Summary = localMatches.Count > 0
                    ? $"類似する記事が {localMatches.Count} 件見つかりました（ローカル判定）。内容を確認して続行するか判断してください。"
                    : "内容が重複する記事は見つかりませんでした（ローカル判定）。"
            };
        }

        // Stage 2: Selective AI semantic evaluation on ambiguous / candidate band only
        try
        {
            var aiInput = aiCandidates.Select(s => new AiDuplicateCandidateInput
            {
                CandidateId = s.Candidate.Id,
                SourceKind = s.Candidate.SourceKind == DuplicateCandidateSourceKind.ScheduledJob ? "予約済み記事" : "投稿済み記事",
                Title = s.Candidate.Title,
                Summary = s.Candidate.Summary,
                Tags = s.Candidate.Tags,
                SameSeries = !string.IsNullOrWhiteSpace(targetArticle.SeriesId) &&
                             string.Equals(targetArticle.SeriesId, s.Candidate.SeriesId, StringComparison.OrdinalIgnoreCase),
                LocalScore = Math.Round(s.AdjustedScore, 3)
            }).ToList();

            var aiEval = await _textAiService.EvaluateDuplicateSimilarityAsync(targetArticle, aiInput, settings, ct);
            var candidateMap = aiCandidates.ToDictionary(s => s.Candidate.Id, StringComparer.OrdinalIgnoreCase);
            var matches = new List<DuplicateMatchItem>();

            foreach (var judgment in aiEval.Judgments)
            {
                if (!judgment.IsContentDuplicate || !candidateMap.TryGetValue(judgment.CandidateId, out var sc))
                {
                    continue;
                }

                var level = ParseRiskLevel(judgment.RiskLevel);
                if (level is DuplicateRiskLevel.None or DuplicateRiskLevel.Low)
                {
                    continue;
                }

                if (settings.DuplicateCheckSensitivity == DuplicateCheckSensitivity.Relaxed && level != DuplicateRiskLevel.High)
                {
                    continue;
                }

                matches.Add(new DuplicateMatchItem
                {
                    SourceKind = sc.Candidate.SourceKind,
                    RecordId = sc.Candidate.Id,
                    Title = sc.Candidate.Title,
                    Summary = sc.Candidate.Summary,
                    Tags = sc.Candidate.Tags,
                    Timestamp = sc.Candidate.Timestamp,
                    ArticleUrl = sc.Candidate.ArticleUrl,
                    LocalScore = Math.Round(sc.AdjustedScore, 3),
                    Level = level,
                    Reason = string.IsNullOrWhiteSpace(judgment.Reason)
                        ? "記事内容の重複が疑われます。"
                        : judgment.Reason.Trim()
                });
            }

            // Preserve unambiguous identical matches even if AI missed them
            foreach (var ob in obviousMatches)
            {
                if (!matches.Any(m => string.Equals(m.RecordId, ob.Candidate.Id, StringComparison.OrdinalIgnoreCase)))
                {
                    matches.Add(CreateLocalMatchItem(ob, DuplicateRiskLevel.High, "タイトルおよび本文要約が非常に高く一致しています。"));
                }
            }

            matches = matches
                .OrderByDescending(m => m.Level)
                .ThenByDescending(m => m.LocalScore)
                .ToList();

            return new DuplicateCheckResult
            {
                UsedAi = true,
                AiSkippedAsUnnecessary = false,
                Matches = matches,
                Summary = matches.Count > 0
                    ? $"内容が重複する可能性のある記事が {matches.Count} 件見つかりました。内容を確認して続行するか判断してください。"
                    : "AI判定の結果、記事内容の重複はありませんでした（テーマの継続・続報等は重複対象外）。"
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Safe fallback to Stage 1 local evaluation — NEVER switches to pay-as-you-go API.
            var fallbackMatches = BuildLocalOnlyMatches(aiCandidates, thresholds);
            return new DuplicateCheckResult
            {
                UsedAi = false,
                FallbackNotice = $"AIによる類似判定を実行できなかったため、ローカル類似度判定にフォールバックしました（{ex.Message}）。",
                Matches = fallbackMatches,
                Summary = fallbackMatches.Count > 0
                    ? $"ローカル類似度判定により類似記事が {fallbackMatches.Count} 件見つかりました（AI判定スキップ）。"
                    : "ローカル類似度判定では重複の疑いがある記事は見つかりませんでした（AI判定スキップ）。"
            };
        }
    }

    public static string BuildComparableExcerpt(BlogArticle article)
    {
        if (!string.IsNullOrWhiteSpace(article.Summary))
        {
            return article.Summary.Trim();
        }

        var cleaned = MarkerRegex().Replace(article.BodyMarkdown ?? string.Empty, " ");
        cleaned = MarkdownPunctRegex().Replace(cleaned, " ");
        cleaned = MultiWhitespaceRegex().Replace(cleaned, " ").Trim();
        return cleaned.Length <= 300 ? cleaned : cleaned[..300];
    }

    internal static double ComputeCharNgramCosine(string a, string b)
    {
        var na = NormalizeForNgram(a);
        var nb = NormalizeForNgram(b);
        if (na.Length == 0 || nb.Length == 0)
        {
            return 0.0;
        }

        if (string.Equals(na, nb, StringComparison.Ordinal))
        {
            return 1.0;
        }

        var v2 = Cosine(ExtractNgrams(na, 2), ExtractNgrams(nb, 2));
        var v3 = na.Length >= 3 && nb.Length >= 3
            ? Cosine(ExtractNgrams(na, 3), ExtractNgrams(nb, 3))
            : v2;

        return (v2 * 0.55) + (v3 * 0.45);
    }

    internal static string? DetectNonDuplicateProgressionHint(
        string targetTitle,
        string targetSummary,
        string? targetSeriesId,
        string candTitle,
        string candSummary,
        string? candSeriesId)
    {
        // 1. Different version numbers (e.g., 0.1.0 vs 0.2.0, v1 vs v2)
        var targetVersions = ExtractVersionTokens(targetTitle);
        var candVersions = ExtractVersionTokens(candTitle);
        if (targetVersions.Count > 0 && candVersions.Count > 0 &&
            !targetVersions.SetEquals(candVersions))
        {
            return "バージョン番号が異なる更新記事";
        }

        // 2. Different episode / part numbers (e.g., 第1話 vs 第2話, #1 vs #2, Part 1 vs Part 2)
        var targetEp = ExtractEpisodeTokens(targetTitle);
        var candEp = ExtractEpisodeTokens(candTitle);
        if (targetEp.Count > 0 && candEp.Count > 0 &&
            !targetEp.SetEquals(candEp))
        {
            return "話数・パートが異なる続編記事";
        }

        // 3. Explicit follow-up / update / new-solution keywords on one side only
        var targetHasFollowUp = FollowUpCueRegex().IsMatch(targetTitle);
        var candHasFollowUp = FollowUpCueRegex().IsMatch(candTitle);
        if (targetHasFollowUp != candHasFollowUp)
        {
            return "続報・新解決策・継続考察を示す表記あり";
        }

        // 4. Same series with distinct titles (different episode in same series)
        if (!string.IsNullOrWhiteSpace(targetSeriesId) &&
            string.Equals(targetSeriesId, candSeriesId, StringComparison.OrdinalIgnoreCase))
        {
            var titleSim = ComputeCharNgramCosine(targetTitle, candTitle);
            if (titleSim < 0.72)
            {
                return "同一連載の別エピソード";
            }
        }

        return null;
    }

    private static List<ComparisonCandidate> BuildCandidates(
        BlogArticle targetArticle,
        IReadOnlyList<PublishedArticleRecord> publishedRecords,
        IReadOnlyList<ScheduledPublishJob> scheduledJobs)
    {
        var list = new List<ComparisonCandidate>();

        foreach (var rec in publishedRecords)
        {
            if (string.IsNullOrWhiteSpace(rec.Title) && string.IsNullOrWhiteSpace(rec.Summary))
            {
                continue;
            }

            list.Add(new ComparisonCandidate(
                DuplicateCandidateSourceKind.PublishedArticle,
                rec.RecordId,
                rec.Title,
                rec.Summary,
                PublishedArticleRecord.NormalizeTags(rec.Tags),
                rec.PublishedAt,
                rec.ArticleUrl,
                rec.SeriesId));
        }

        foreach (var job in scheduledJobs)
        {
            if (!job.IsComparisonTargetForDuplicateCheck)
            {
                continue;
            }

            // Exclude the target article itself when re-scheduling
            if (string.Equals(job.ArticleId, targetArticle.Id, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(job.ArticleTitleSnapshot) && string.IsNullOrWhiteSpace(job.ArticleSummarySnapshot))
            {
                continue;
            }

            list.Add(new ComparisonCandidate(
                DuplicateCandidateSourceKind.ScheduledJob,
                job.JobId,
                job.ArticleTitleSnapshot,
                job.ArticleSummarySnapshot,
                PublishedArticleRecord.NormalizeTags(job.ResolvedTags),
                job.ScheduledAt,
                job.PublishedNoteUrl ?? job.NoteDraftUrl,
                job.SeriesId));
        }

        return list;
    }

    private static List<DuplicateMatchItem> BuildLocalOnlyMatches(
        List<ScoredCandidate> candidates,
        SimilarityThresholds thresholds)
    {
        var matches = new List<DuplicateMatchItem>();
        foreach (var sc in candidates)
        {
            if (sc.AdjustedScore < thresholds.LocalWarnMedium)
            {
                continue;
            }

            var level = sc.AdjustedScore >= thresholds.LocalWarnHigh
                ? DuplicateRiskLevel.High
                : DuplicateRiskLevel.Medium;

            var reason = sc.TitleScore >= 0.80
                ? $"タイトルの類似度が高いです（総合スコア {sc.AdjustedScore:P0}）。"
                : $"タイトル・要約・タグに類似傾向があります（総合スコア {sc.AdjustedScore:P0}）。";

            matches.Add(CreateLocalMatchItem(sc, level, reason));
        }

        return matches
            .OrderByDescending(m => m.Level)
            .ThenByDescending(m => m.LocalScore)
            .ToList();
    }

    private static DuplicateMatchItem CreateLocalMatchItem(ScoredCandidate sc, DuplicateRiskLevel level, string reason) =>
        new()
        {
            SourceKind = sc.Candidate.SourceKind,
            RecordId = sc.Candidate.Id,
            Title = sc.Candidate.Title,
            Summary = sc.Candidate.Summary,
            Tags = sc.Candidate.Tags,
            Timestamp = sc.Candidate.Timestamp,
            ArticleUrl = sc.Candidate.ArticleUrl,
            LocalScore = Math.Round(sc.AdjustedScore, 3),
            Level = level,
            Reason = reason
        };

    private static SimilarityThresholds GetThresholds(DuplicateCheckSensitivity sensitivity) => sensitivity switch
    {
        DuplicateCheckSensitivity.Strict => new SimilarityThresholds(AiCandidateFloor: 0.14, LocalWarnMedium: 0.35, LocalWarnHigh: 0.62),
        DuplicateCheckSensitivity.Relaxed => new SimilarityThresholds(AiCandidateFloor: 0.25, LocalWarnMedium: 0.55, LocalWarnHigh: 0.78),
        _ => new SimilarityThresholds(AiCandidateFloor: 0.18, LocalWarnMedium: 0.45, LocalWarnHigh: 0.70)
    };

    private static DuplicateRiskLevel ParseRiskLevel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return DuplicateRiskLevel.None;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "high" => DuplicateRiskLevel.High,
            "medium" => DuplicateRiskLevel.Medium,
            "low" => DuplicateRiskLevel.Low,
            _ => DuplicateRiskLevel.None
        };
    }

    private static int CountSharedTags(List<string> a, List<string> b)
    {
        if (a.Count == 0 || b.Count == 0)
        {
            return 0;
        }

        var set = new HashSet<string>(a, StringComparer.OrdinalIgnoreCase);
        return b.Count(set.Contains);
    }

    private static double ComputeTagJaccard(List<string> a, List<string> b)
    {
        if (a.Count == 0 || b.Count == 0)
        {
            return 0.0;
        }

        var setA = new HashSet<string>(a, StringComparer.OrdinalIgnoreCase);
        var setB = new HashSet<string>(b, StringComparer.OrdinalIgnoreCase);
        int intersection = setA.Count(setB.Contains);
        int union = setA.Count + setB.Count - intersection;
        return union == 0 ? 0.0 : (double)intersection / union;
    }

    private static string NormalizeForNgram(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var lower = text.Normalize(System.Text.NormalizationForm.FormKC).ToLowerInvariant();
        return NonContentCharRegex().Replace(lower, string.Empty);
    }

    private static Dictionary<string, int> ExtractNgrams(string normalized, int n)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        if (normalized.Length <= n)
        {
            counts[normalized] = 1;
            return counts;
        }

        for (int i = 0; i <= normalized.Length - n; i++)
        {
            var gram = normalized.Substring(i, n);
            counts[gram] = counts.TryGetValue(gram, out var c) ? c + 1 : 1;
        }

        return counts;
    }

    private static double Cosine(Dictionary<string, int> a, Dictionary<string, int> b)
    {
        if (a.Count == 0 || b.Count == 0)
        {
            return 0.0;
        }

        double dot = 0;
        double normA = 0;
        double normB = 0;
        foreach (var (k, v) in a)
        {
            normA += (double)v * v;
            if (b.TryGetValue(k, out var bv))
            {
                dot += (double)v * bv;
            }
        }
        foreach (var v in b.Values)
        {
            normB += (double)v * v;
        }

        var denom = Math.Sqrt(normA) * Math.Sqrt(normB);
        return denom <= 0 ? 0.0 : dot / denom;
    }

    private static HashSet<string> ExtractVersionTokens(string text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in VersionTokenRegex().Matches(text ?? string.Empty))
        {
            set.Add(m.Groups[1].Value);
        }
        return set;
    }

    private static HashSet<string> ExtractEpisodeTokens(string text)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in EpisodeTokenRegex().Matches(text ?? string.Empty))
        {
            var token = !string.IsNullOrEmpty(m.Groups[1].Value)
                ? m.Groups[1].Value
                : m.Groups[2].Value;
            if (!string.IsNullOrEmpty(token))
            {
                set.Add(token);
            }
        }
        return set;
    }

    private sealed record ComparisonCandidate(
        DuplicateCandidateSourceKind SourceKind,
        string Id,
        string Title,
        string Summary,
        List<string> Tags,
        DateTimeOffset Timestamp,
        string? ArticleUrl,
        string? SeriesId);

    private sealed record ScoredCandidate(
        ComparisonCandidate Candidate,
        double RawScore,
        double AdjustedScore,
        double TitleScore,
        double SummaryScore,
        int TagOverlapCount,
        string? ProgressionHint);

    private sealed record SimilarityThresholds(
        double AiCandidateFloor,
        double LocalWarnMedium,
        double LocalWarnHigh);

    [GeneratedRegex(@"\{\{ILLUSTRATION:[^}]+\}\}", RegexOptions.IgnoreCase)]
    private static partial Regex MarkerRegex();

    [GeneratedRegex(@"[#>*_`\[\]\(\)]+")]
    private static partial Regex MarkdownPunctRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiWhitespaceRegex();

    [GeneratedRegex(@"[\s\p{P}\p{S}]+")]
    private static partial Regex NonContentCharRegex();

    [GeneratedRegex(@"(?:v|ver\.?|version\s*)?(\d+\.\d+(?:\.\d+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex VersionTokenRegex();

    [GeneratedRegex(@"(?:第\s*(\d+)\s*[話回章部]|(?:part|vol\.?|episode|ep\.?|#)\s*(\d+))", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeTokenRegex();

    [GeneratedRegex(@"(続報|その後|追記|続編|アップデート|バージョンアップ|改善版|新解決|再検証|改訂|第2弾|第3弾|その2|その3|後編|完結編)", RegexOptions.IgnoreCase)]
    private static partial Regex FollowUpCueRegex();
}
