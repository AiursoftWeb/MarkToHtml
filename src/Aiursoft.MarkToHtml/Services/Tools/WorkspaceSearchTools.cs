using System.ComponentModel;
using System.Globalization;
using System.Text;
using Aiursoft.MarkToHtml.Entities;
using Aiursoft.MarkToHtml.Services.Agent;
using Aiursoft.Scanner.Abstractions;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;

namespace Aiursoft.MarkToHtml.Services.Tools;

[McpServerToolType]
public class WorkspaceSearchTools(
    CurrentUserService currentUser,
    TemplateDbContext db,
    DocumentAccessService accessService,
    DocumentVectorSearchService vectorSearch) : IScopedDependency
{
    private const int MaxLinesPerRead = 200;

    [McpServerTool]
    [Description(
        "Search across documents the current user owns or that have been explicitly shared with them. " +
        "Uses semantic vector search when enabled combined with keyword matching on titles and content. " +
        "Returns matching documents with their citation label (e.g. [D1]), documentId, permission level, and relevant excerpts. " +
        "Always cite documents using their exact [D#] label when answering based on search results.")]
    public async Task<string> SearchAccessibleDocuments(
        [Description("Search query describing the topic, title, or keywords to find")]
        string query,
        [Description("Optional folder ID to restrict search to one of the user's own folders")]
        int? folderId = null,
        [Description("Maximum number of matching documents to return (1-10, default 6)")]
        int maxResults = 6)
    {
        if (string.IsNullOrWhiteSpace(currentUser.UserId))
            return "Error: Authenticated user context is required.";

        if (string.IsNullOrWhiteSpace(query))
            return "Error: Search query cannot be empty.";

        maxResults = Math.Clamp(maxResults, 1, 10);
        var trimmedQuery = query.Trim();
        var userId = currentUser.UserId;
        var userRoleIds = await accessService.GetUserRoleIdsAsync(userId);

        var baseQuery = await accessService.BuildReadableDocumentsQueryAsync(userId);
        if (folderId.HasValue)
        {
            baseQuery = baseQuery.Where(d => d.UserId == userId && d.FolderId == folderId.Value);
        }

        var merged = new List<MarkdownDocument>();
        var seenIds = new HashSet<Guid>();

        // 1. Semantic vector search first (strictly scoped to baseQuery)
        try
        {
            var (usedAi, vectorHits, _) = await vectorSearch.SearchAsync(baseQuery, trimmedQuery, page: 1, pageSize: maxResults);
            if (usedAi)
            {
                foreach (var doc in vectorHits)
                {
                    if (seenIds.Add(doc.Id))
                        merged.Add(doc);
                }
            }
        }
        catch
        {
            // Fall through to keyword search seamlessly
        }

        // 2. Keyword search (covers newly created / un-embedded docs and exact phrases)
        if (merged.Count < maxResults)
        {
            var lowerQuery = trimmedQuery.ToLowerInvariant();
            var tokens = ExtractSearchTokens(trimmedQuery);

            var keywordCandidates = await baseQuery
                .Include(d => d.Folder)
                .Include(d => d.DocumentShares)
                .Where(d =>
                    (d.Title != null && d.Title.ToLower().Contains(lowerQuery)) ||
                    (d.Content != null && d.Content.ToLower().Contains(lowerQuery)))
                .OrderByDescending(d => d.UpdatedAt)
                .Take(maxResults * 2)
                .ToListAsync();

            // If full-phrase match found few hits and there are multiple tokens, broaden to token matches
            if (keywordCandidates.Count < maxResults && tokens.Count > 1)
            {
                var allReadable = await baseQuery
                    .Include(d => d.Folder)
                    .Include(d => d.DocumentShares)
                    .OrderByDescending(d => d.UpdatedAt)
                    .Take(120)
                    .ToListAsync();

                var tokenMatches = allReadable
                    .Select(d => new
                    {
                        Doc = d,
                        Score = ScoreDocumentByTokens(d, tokens)
                    })
                    .Where(x => x.Score > 0)
                    .OrderByDescending(x => x.Score)
                    .ThenByDescending(x => x.Doc.UpdatedAt)
                    .Take(maxResults * 2)
                    .Select(x => x.Doc);

                foreach (var doc in tokenMatches)
                {
                    if (keywordCandidates.All(c => c.Id != doc.Id))
                        keywordCandidates.Add(doc);
                }
            }

            foreach (var doc in keywordCandidates)
            {
                if (merged.Count >= maxResults) break;
                if (seenIds.Add(doc.Id))
                    merged.Add(doc);
            }
        }

        currentUser.LastToolResultCount = merged.Count;

        if (merged.Count == 0)
            return $"No accessible documents matched \"{trimmedQuery}\". Try different keywords or use ListMyFoldersAndDocuments to browse available documents.";

        // Load folder names for vector hits that didn't include Folder navigation
        var missingFolderIds = merged
            .Where(d => d.FolderId.HasValue && d.Folder == null)
            .Select(d => d.FolderId!.Value)
            .Distinct()
            .ToList();
        var folderMap = missingFolderIds.Count > 0
            ? await db.MarkdownDocumentFolders
                .AsNoTracking()
                .Where(f => missingFolderIds.Contains(f.Id))
                .ToDictionaryAsync(f => f.Id, f => f.Name)
            : new Dictionary<int, string>();

        var sb = new StringBuilder();
        sb.AppendLine($"Found {merged.Count} accessible document(s) matching \"{trimmedQuery}\":");
        sb.AppendLine();

        var searchTerms = ExtractSearchTokens(trimmedQuery);
        foreach (var doc in merged)
        {
            var level = DocumentAccessService.ResolveAccessLevel(doc, userId, userRoleIds);
            var title = string.IsNullOrWhiteSpace(doc.Title) ? "Untitled Document" : doc.Title;
            var url = DocumentAccessService.GetDocumentUrl(doc.Id, level);
            var accessLabel = DocumentAccessService.GetAccessDisplayLabel(level);
            var citation = currentUser.RegisterCitation(doc.Id, title, url, accessLabel);

            var folderName = doc.Folder?.Name
                ?? (doc.FolderId.HasValue && folderMap.TryGetValue(doc.FolderId.Value, out var name) ? name : null);
            var content = doc.Id == currentUser.DocumentId && !string.IsNullOrEmpty(currentUser.DocumentContent)
                ? currentUser.DocumentContent
                : doc.Content ?? string.Empty;
            var excerpt = ExtractBestExcerpt(content, trimmedQuery, searchTerms);

            sb.Append($"[{citation.Label}] {title}");
            if (doc.Id == currentUser.DocumentId)
                sb.Append(" (currently open)");
            sb.AppendLine();
            sb.AppendLine($"  DocumentId: {doc.Id}");
            sb.AppendLine($"  Access: {accessLabel}" + (folderName != null ? $" | Folder: {folderName}" : ""));
            sb.AppendLine(CultureInfo.InvariantCulture, $"  UpdatedAt: {doc.UpdatedAt:yyyy-MM-dd HH:mm} UTC");
            if (!string.IsNullOrWhiteSpace(excerpt))
            {
                sb.AppendLine($"  Excerpt: {excerpt}");
            }
            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }

    [McpServerTool]
    [Description(
        "List folders and documents the current user owns, plus documents explicitly shared with them. " +
        "Pass folderId to browse inside a specific owned folder, or leave null for the root workspace view. " +
        "Returns document IDs so you can call ReadDocument to inspect any document in detail.")]
    public async Task<string> ListMyFoldersAndDocuments(
        [Description("Optional owned folder ID to browse. Leave null for root folders, root documents, and shared documents.")]
        int? folderId = null)
    {
        if (string.IsNullOrWhiteSpace(currentUser.UserId))
            return "Error: Authenticated user context is required.";

        var userId = currentUser.UserId;
        var userRoleIds = await accessService.GetUserRoleIdsAsync(userId);

        if (folderId.HasValue)
        {
            var ownsFolder = await db.MarkdownDocumentFolders
                .AsNoTracking()
                .AnyAsync(f => f.Id == folderId.Value && f.UserId == userId);
            if (!ownsFolder)
                return "Error: Folder not found or you do not have permission to access it.";
        }

        var folders = await db.MarkdownDocumentFolders
            .AsNoTracking()
            .Where(f => f.UserId == userId && f.ParentFolderId == folderId)
            .OrderBy(f => f.Name)
            .Take(40)
            .ToListAsync();

        var ownDocs = await db.MarkdownDocuments
            .AsNoTracking()
            .Where(d => d.UserId == userId && d.FolderId == folderId)
            .OrderByDescending(d => d.UpdatedAt)
            .Take(40)
            .Select(d => new { d.Id, d.Title, d.UpdatedAt })
            .ToListAsync();

        var sharedDocs = folderId == null
            ? await db.MarkdownDocuments
                .AsNoTracking()
                .Include(d => d.DocumentShares)
                .Where(d =>
                    d.UserId != userId &&
                    d.DocumentShares.Any(s =>
                        s.SharedWithUserId == userId ||
                        (s.SharedWithRoleId != null && userRoleIds.Contains(s.SharedWithRoleId))))
                .OrderByDescending(d => d.UpdatedAt)
                .Take(40)
                .ToListAsync()
            : [];

        currentUser.LastToolResultCount = folders.Count + ownDocs.Count + sharedDocs.Count;

        var sb = new StringBuilder();
        sb.AppendLine(folderId.HasValue
            ? $"Contents of folder #{folderId.Value}:"
            : "Workspace overview (root):");

        if (folders.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Folders:");
            foreach (var f in folders)
            {
                sb.AppendLine($"- [Folder #{f.Id}] {f.Name}");
            }
        }

        if (ownDocs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("My Documents:");
            foreach (var d in ownDocs)
            {
                var title = string.IsNullOrWhiteSpace(d.Title) ? "Untitled Document" : d.Title;
                var currentMark = d.Id == currentUser.DocumentId ? " (currently open)" : "";
                sb.AppendLine(CultureInfo.InvariantCulture, $"- {title}{currentMark} | DocumentId: {d.Id} | Updated: {d.UpdatedAt:yyyy-MM-dd HH:mm} UTC");
            }
        }

        if (sharedDocs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Shared With Me:");
            foreach (var d in sharedDocs)
            {
                var level = DocumentAccessService.ResolveAccessLevel(d, userId, userRoleIds);
                var title = string.IsNullOrWhiteSpace(d.Title) ? "Untitled Document" : d.Title;
                var accessLabel = DocumentAccessService.GetAccessDisplayLabel(level);
                var currentMark = d.Id == currentUser.DocumentId ? " (currently open)" : "";
                sb.AppendLine(CultureInfo.InvariantCulture, $"- {title}{currentMark} | DocumentId: {d.Id} | Access: {accessLabel} | Updated: {d.UpdatedAt:yyyy-MM-dd HH:mm} UTC");
            }
        }

        if (folders.Count == 0 && ownDocs.Count == 0 && sharedDocs.Count == 0)
        {
            sb.AppendLine("No folders or documents found here.");
        }

        return sb.ToString().TrimEnd();
    }

    [McpServerTool]
    [Description(
        "Read a specific accessible document by its DocumentId with 1-based line numbers. " +
        "Works for any document the user owns, has shared access to, or is currently viewing. " +
        "Returns up to 200 lines per call along with its citation label [D#].")]
    public async Task<string> ReadDocument(
        [Description("The GUID of the document to read (obtained from SearchAccessibleDocuments or ListMyFoldersAndDocuments)")]
        string documentId,
        [Description("Starting line number (1-based, inclusive, default 1)")]
        int startLine = 1,
        [Description("Ending line number (1-based, inclusive, default 120, max 200 lines per call)")]
        int endLine = 120)
    {
        if (string.IsNullOrWhiteSpace(currentUser.UserId))
            return "Error: Authenticated user context is required.";

        if (string.IsNullOrWhiteSpace(documentId) || !Guid.TryParse(documentId.Trim(), out var parsedId) || parsedId == Guid.Empty)
            return "Error: Invalid documentId. Provide a valid document GUID.";

        var allowPublic = currentUser.IsPublicContextDocument && parsedId == currentUser.DocumentId;
        var access = await accessService.GetAccessLevelAsync(currentUser.UserId, parsedId, allowPublicRead: allowPublic);
        if (access.Level == DocumentAccessLevel.None || access.Document == null)
            return "Error: Document not found or you do not have permission to access it.";

        var doc = access.Document;
        var title = string.IsNullOrWhiteSpace(doc.Title) ? "Untitled Document" : doc.Title;
        var url = DocumentAccessService.GetDocumentUrl(doc.Id, access.Level);
        var accessLabel = DocumentAccessService.GetAccessDisplayLabel(access.Level, access.IsPublicOnly);
        var citation = currentUser.RegisterCitation(doc.Id, title, url, accessLabel);
        currentUser.LastToolResultCount = 1;

        var content = doc.Id == currentUser.DocumentId && !string.IsNullOrEmpty(currentUser.DocumentContent)
            ? currentUser.DocumentContent
            : doc.Content ?? string.Empty;

        var lines = content.Split('\n');
        var totalLines = lines.Length;
        startLine = Math.Clamp(startLine, 1, Math.Max(1, totalLines));
        var maxEnd = Math.Min(totalLines, startLine + MaxLinesPerRead - 1);
        endLine = Math.Clamp(endLine, startLine, maxEnd);

        var sb = new StringBuilder();
        sb.AppendLine($"[{citation.Label}] {title}");
        sb.AppendLine($"DocumentId: {doc.Id} | Access: {accessLabel} | Lines {startLine}-{endLine} of {totalLines}");
        if (doc.Id != currentUser.DocumentId || !currentUser.CanEditDocument)
        {
            sb.AppendLine("Note: Read-only reference. Do NOT attempt to edit this document with ReplaceText.");
        }
        sb.AppendLine();

        var width = totalLines.ToString().Length;
        for (var i = startLine - 1; i < endLine; i++)
        {
            sb.Append((i + 1).ToString().PadLeft(width));
            sb.Append('|');
            sb.AppendLine(lines[i]);
        }

        if (endLine < totalLines)
        {
            sb.AppendLine();
            sb.AppendLine($"... ({totalLines - endLine} more lines remaining. Call ReadDocument with startLine={endLine + 1} to continue.)");
        }

        return sb.ToString().TrimEnd();
    }

    private static List<string> ExtractSearchTokens(string query)
    {
        return query
            .Split([' ', '\t', '\r', '\n', ',', '，', '。', '？', '?', '!', '！', '/', '\\', '-', '_'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => t.Length >= 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .ToList();
    }

    private static int ScoreDocumentByTokens(MarkdownDocument doc, List<string> tokens)
    {
        var score = 0;
        var title = doc.Title ?? string.Empty;
        var content = doc.Content ?? string.Empty;
        foreach (var token in tokens)
        {
            if (title.Contains(token, StringComparison.OrdinalIgnoreCase))
                score += 3;
            if (content.Contains(token, StringComparison.OrdinalIgnoreCase))
                score += 1;
        }
        return score;
    }

    private static string ExtractBestExcerpt(string content, string fullQuery, List<string> tokens)
    {
        if (string.IsNullOrWhiteSpace(content))
            return string.Empty;

        var idx = content.IndexOf(fullQuery, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            foreach (var token in tokens)
            {
                idx = content.IndexOf(token, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0) break;
            }
        }

        var start = idx >= 0 ? Math.Max(0, idx - 80) : 0;
        var length = Math.Min(280, content.Length - start);
        var snippet = content.Substring(start, length)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();

        while (snippet.Contains("  ", StringComparison.Ordinal))
            snippet = snippet.Replace("  ", " ", StringComparison.Ordinal);

        if (start > 0) snippet = "…" + snippet;
        if (start + length < content.Length) snippet += "…";
        return snippet;
    }
}
