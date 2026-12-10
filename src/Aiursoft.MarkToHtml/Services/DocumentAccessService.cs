using Aiursoft.MarkToHtml.Entities;
using Aiursoft.Scanner.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.MarkToHtml.Services;

public enum DocumentAccessLevel
{
    None,
    ReadOnly,
    Editable,
    Owner
}

public sealed record DocumentAccessResult(
    DocumentAccessLevel Level,
    MarkdownDocument? Document,
    bool DocumentExists,
    bool IsPublicOnly);

/// <summary>
/// Centralized document permission queries for the authenticated AI workspace assistant.
/// Enforces strict own + explicitly shared boundaries without administrative all-document overrides.
/// </summary>
public class DocumentAccessService(TemplateDbContext db) : IScopedDependency
{
    public async Task<List<string>> GetUserRoleIdsAsync(string userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return [];

        return await db.UserRoles
            .AsNoTracking()
            .Where(ur => ur.UserId == userId)
            .Select(ur => ur.RoleId)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Returns all documents readable by the user within their workspace:
    /// strictly documents owned by the user or explicitly shared with the user or their roles.
    /// Does NOT include arbitrary public documents or an admin all-documents override.
    /// </summary>
    public async Task<IQueryable<MarkdownDocument>> BuildReadableDocumentsQueryAsync(
        string userId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return db.MarkdownDocuments.Where(_ => false);

        var userRoleIds = await GetUserRoleIdsAsync(userId, ct);

        return db.MarkdownDocuments
            .AsNoTracking()
            .Where(d =>
                d.UserId == userId ||
                d.DocumentShares.Any(s =>
                    s.SharedWithUserId == userId ||
                    (s.SharedWithRoleId != null && userRoleIds.Contains(s.SharedWithRoleId))));
    }

    public async Task<DocumentAccessResult> GetAccessLevelAsync(
        string userId,
        Guid documentId,
        bool allowPublicRead = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId) || documentId == Guid.Empty)
            return new DocumentAccessResult(DocumentAccessLevel.None, null, false, false);

        var document = await db.MarkdownDocuments
            .AsNoTracking()
            .Include(d => d.Folder)
            .Include(d => d.DocumentShares)
            .FirstOrDefaultAsync(d => d.Id == documentId, ct);

        if (document == null)
            return new DocumentAccessResult(DocumentAccessLevel.None, null, false, false);

        if (document.UserId == userId)
            return new DocumentAccessResult(DocumentAccessLevel.Owner, document, true, false);

        var userRoleIds = await GetUserRoleIdsAsync(userId, ct);
        var matchingShares = document.DocumentShares
            .Where(s =>
                s.SharedWithUserId == userId ||
                (s.SharedWithRoleId != null && userRoleIds.Contains(s.SharedWithRoleId)))
            .ToList();

        if (matchingShares.Any(s => s.Permission == SharePermission.Editable))
            return new DocumentAccessResult(DocumentAccessLevel.Editable, document, true, false);

        if (matchingShares.Count > 0)
            return new DocumentAccessResult(DocumentAccessLevel.ReadOnly, document, true, false);

        if (allowPublicRead && document.IsPublic)
            return new DocumentAccessResult(DocumentAccessLevel.ReadOnly, document, true, true);

        return new DocumentAccessResult(DocumentAccessLevel.None, null, true, false);
    }

    public async Task<bool> CanEditAsync(string userId, Guid documentId, CancellationToken ct = default)
    {
        var result = await GetAccessLevelAsync(userId, documentId, allowPublicRead: false, ct);
        return result.Level is DocumentAccessLevel.Owner or DocumentAccessLevel.Editable;
    }

    public static DocumentAccessLevel ResolveAccessLevel(
        MarkdownDocument document,
        string userId,
        IReadOnlyCollection<string> userRoleIds)
    {
        if (document.UserId == userId)
            return DocumentAccessLevel.Owner;

        var matchingShares = document.DocumentShares
            .Where(s =>
                s.SharedWithUserId == userId ||
                (s.SharedWithRoleId != null && userRoleIds.Contains(s.SharedWithRoleId)))
            .ToList();

        if (matchingShares.Any(s => s.Permission == SharePermission.Editable))
            return DocumentAccessLevel.Editable;

        if (matchingShares.Count > 0)
            return DocumentAccessLevel.ReadOnly;

        return DocumentAccessLevel.None;
    }

    public static string GetDocumentUrl(Guid documentId, DocumentAccessLevel level) =>
        level is DocumentAccessLevel.Owner or DocumentAccessLevel.Editable
            ? $"/Home/Edit/{documentId}"
            : $"/share/{documentId}";

    public static string GetAccessDisplayLabel(DocumentAccessLevel level, bool isPublicOnly = false) =>
        level switch
        {
            DocumentAccessLevel.Owner => "Owned",
            DocumentAccessLevel.Editable => "Shared (Editable)",
            DocumentAccessLevel.ReadOnly when isPublicOnly => "Public (Read-only)",
            DocumentAccessLevel.ReadOnly => "Shared (Read-only)",
            _ => "No Access"
        };
}
