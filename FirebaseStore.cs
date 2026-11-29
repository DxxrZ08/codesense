using Google.Cloud.Firestore;
using System.Security.Cryptography;
using System.Text;

public sealed class FirebaseStore
{
    private readonly FirestoreDb? db;
    public bool IsAvailable => db is not null;
    public string? ErrorMessage { get; }

    public FirebaseStore(string projectId, string credentialPath, string? credentialJson = null)
    {
        try
        {
            Google.Apis.Auth.OAuth2.GoogleCredential credential;
            if (!string.IsNullOrWhiteSpace(credentialJson))
            {
                credential = Google.Apis.Auth.OAuth2.CredentialFactory.FromJson<Google.Apis.Auth.OAuth2.ServiceAccountCredential>(credentialJson).ToGoogleCredential();
            }
            else
            {
                if (!File.Exists(credentialPath))
                {
                    ErrorMessage = $"Firebase credential file not found at: {credentialPath}";
                    return;
                }
                credential = Google.Apis.Auth.OAuth2.CredentialFactory.FromFile<Google.Apis.Auth.OAuth2.ServiceAccountCredential>(credentialPath).ToGoogleCredential();
            }
            db = new FirestoreDbBuilder { ProjectId = projectId, Credential = credential }.Build();
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to initialize Firestore ({ex.GetType().Name}): {ex.Message}";
        }
    }

    public async Task PingAsync()
    {
        if (db is null) throw new InvalidOperationException(ErrorMessage ?? "Firestore is unavailable.");
        await db.Collection("_health").Document("ping").SetAsync(new Dictionary<string, object>
        {
            ["at"] = Timestamp.GetCurrentTimestamp()
        });
    }

    public async Task<AccountDocument?> GetUserAsync(string id)
    {
        if (db is null) return null;
        var s = await db.Collection("users").Document(id).GetSnapshotAsync();
        return s.Exists ? ConvertAccount(s) : null;
    }

    public async Task<AccountDocument?> GetUserByEmailAsync(string email)
    {
        if (db is null) return null;
        var norm = email.Trim().ToUpperInvariant();
        var s = await db.Collection("users").WhereEqualTo("normalizedEmail", norm).Limit(1).GetSnapshotAsync();
        if (s.Documents.Count == 0)
        {
            s = await db.Collection("users").WhereEqualTo("NormalizedEmail", norm).Limit(1).GetSnapshotAsync();
        }
        var doc = s.Documents.FirstOrDefault();
        return doc is not null ? ConvertAccount(doc) : null;
    }

    public async Task<bool> CreateUserAsync(AccountDocument u)
    {
        if (db is null) return false;
        var doc = db.Collection("users").Document(u.Id);
        try
        {
            await db.RunTransactionAsync(async tx =>
            {
                var emailRef = db.Collection("userEmails").Document(u.NormalizedEmail);
                var dup = await tx.GetSnapshotAsync(emailRef);
                if (dup.Exists) throw new DuplicateEmailException();

                var createdTs = Timestamp.FromDateTime(u.CreatedUtc.Kind == DateTimeKind.Utc ? u.CreatedUtc : DateTime.SpecifyKind(u.CreatedUtc, DateTimeKind.Utc));
                var data = new Dictionary<string, object>
                {
                    ["id"] = u.Id,
                    ["Id"] = u.Id,
                    ["email"] = u.Email,
                    ["Email"] = u.Email,
                    ["normalizedEmail"] = u.NormalizedEmail,
                    ["NormalizedEmail"] = u.NormalizedEmail,
                    ["passwordHash"] = u.PasswordHash,
                    ["PasswordHash"] = u.PasswordHash,
                    ["createdUtc"] = createdTs,
                    ["CreatedUtc"] = createdTs,
                    ["role"] = u.Role,
                    ["Role"] = u.Role,
                    ["isDisabled"] = u.IsDisabled,
                    ["IsDisabled"] = u.IsDisabled
                };
                tx.Create(doc, data);
                tx.Create(emailRef, new Dictionary<string, object> { ["userId"] = u.Id, ["UserId"] = u.Id });
            });
            return true;
        }
        catch (DuplicateEmailException) { return false; }
    }

    public async Task UpdateUserAsync(AccountDocument u)
    {
        if (db is null) return;
        var doc = db.Collection("users").Document(u.Id);
        var createdTs = Timestamp.FromDateTime(u.CreatedUtc.Kind == DateTimeKind.Utc ? u.CreatedUtc : DateTime.SpecifyKind(u.CreatedUtc, DateTimeKind.Utc));
        var data = new Dictionary<string, object>
        {
            ["id"] = u.Id,
            ["Id"] = u.Id,
            ["email"] = u.Email,
            ["Email"] = u.Email,
            ["normalizedEmail"] = u.NormalizedEmail,
            ["NormalizedEmail"] = u.NormalizedEmail,
            ["passwordHash"] = u.PasswordHash,
            ["PasswordHash"] = u.PasswordHash,
            ["createdUtc"] = createdTs,
            ["CreatedUtc"] = createdTs,
            ["role"] = u.Role,
            ["Role"] = u.Role,
            ["isDisabled"] = u.IsDisabled,
            ["IsDisabled"] = u.IsDisabled
        };
        await doc.SetAsync(data, SetOptions.MergeAll);
    }

    public async Task UpdateUserRoleAsync(string id, string role)
    {
        if (db is null) return;
        var doc = db.Collection("users").Document(id);
        await doc.SetAsync(new Dictionary<string, object>
        {
            ["role"] = role,
            ["Role"] = role
        }, SetOptions.MergeAll);
    }

    public async Task UpdateUserStatusAsync(string id, bool disabled)
    {
        if (db is null) return;
        var doc = db.Collection("users").Document(id);
        await doc.SetAsync(new Dictionary<string, object>
        {
            ["isDisabled"] = disabled,
            ["IsDisabled"] = disabled
        }, SetOptions.MergeAll);
    }

    public async Task<bool> ClaimFirstAdminAsync(string uid)
    {
        if (db is null) return false;
        var doc = db.Collection("appState").Document("first-admin-assigned");
        return await db.RunTransactionAsync(async tx =>
        {
            var s = await tx.GetSnapshotAsync(doc);
            if (s.Exists) return false;
            tx.Create(doc, new Dictionary<string, object>
            {
                ["userId"] = uid,
                ["UserId"] = uid,
                ["createdUtc"] = Timestamp.GetCurrentTimestamp(),
                ["CreatedUtc"] = Timestamp.GetCurrentTimestamp()
            });
            return true;
        });
    }

    public async Task<List<AccountDocument>> GetUsersAsync()
    {
        if (db is null) return [];
        var s = await db.Collection("users").GetSnapshotAsync();
        return s.Documents.Select(ConvertAccount).OrderByDescending(x => x.CreatedUtc).ToList();
    }

    public async Task<List<ProjectIndexDocument>> GetProjectsAsync(string? uid = null)
    {
        if (db is null) return [];
        var list = new List<ProjectIndexDocument>();
        Query q = db.Collection("projects");
        if (uid != null)
        {
            var s = await q.WhereEqualTo("userId", uid).GetSnapshotAsync();
            if (s.Documents.Count == 0)
                s = await q.WhereEqualTo("UserId", uid).GetSnapshotAsync();
            foreach (var doc in s.Documents) list.Add(ConvertProject(doc));
        }
        else
        {
            var s = await q.GetSnapshotAsync();
            foreach (var doc in s.Documents) list.Add(ConvertProject(doc));
        }
        return list;
    }

    public async Task<ProjectIndexDocument?> GetProjectAsync(string uid, string name)
    {
        if (db is null) return null;
        var s = await db.Collection("projects").Document(ProjectKey(uid, name)).GetSnapshotAsync();
        return s.Exists ? ConvertProject(s) : null;
    }

    public async Task SaveProjectAsync(ProjectIndexDocument p)
    {
        if (db is null) return;
        var doc = db.Collection("projects").Document(ProjectKey(p.UserId, p.Name));
        var updatedTs = Timestamp.FromDateTime(p.UpdatedUtc.Kind == DateTimeKind.Utc ? p.UpdatedUtc : DateTime.SpecifyKind(p.UpdatedUtc, DateTimeKind.Utc));
        var data = new Dictionary<string, object>
        {
            ["id"] = p.Id,
            ["Id"] = p.Id,
            ["userId"] = p.UserId,
            ["UserId"] = p.UserId,
            ["name"] = p.Name,
            ["Name"] = p.Name,
            ["indexId"] = p.IndexId,
            ["IndexId"] = p.IndexId,
            ["files"] = p.Files,
            ["Files"] = p.Files,
            ["snippets"] = p.Snippets,
            ["Snippets"] = p.Snippets,
            ["updatedUtc"] = updatedTs,
            ["UpdatedUtc"] = updatedTs
        };
        await doc.SetAsync(data, SetOptions.MergeAll);
    }

    public async Task AddSnippetsAsync(IEnumerable<SnippetDocument> items)
    {
        if (db is null) return;
        foreach (var chunk in items.Chunk(100))
        {
            var batch = db.StartBatch();
            foreach (var x in chunk)
            {
                var id = string.IsNullOrEmpty(x.Id) ? NewId() : x.Id;
                var doc = db.Collection("snippets").Document(id);
                var data = new Dictionary<string, object?>
                {
                    ["id"] = id,
                    ["userId"] = x.UserId,
                    ["indexId"] = x.IndexId,
                    ["project"] = x.Project,
                    ["filePath"] = x.FilePath,
                    ["startLine"] = x.StartLine,
                    ["endLine"] = x.EndLine,
                    ["content"] = x.Content,
                    ["embedding"] = x.Embedding
                };
                batch.Set(doc, data);
            }
            await batch.CommitAsync();
        }
    }

    public async Task<List<SnippetDocument>> GetSnippetsAsync(string uid, string? project = null)
    {
        if (db is null) return [];
        var list = new List<SnippetDocument>();
        Query q = db.Collection("snippets").WhereEqualTo("userId", uid);
        if (project != null) q = q.WhereEqualTo("project", project);
        var s = await q.GetSnapshotAsync();
        if (s.Documents.Count == 0)
        {
            Query q2 = db.Collection("snippets").WhereEqualTo("UserId", uid);
            if (project != null) q2 = q2.WhereEqualTo("Project", project);
            s = await q2.GetSnapshotAsync();
        }
        foreach (var doc in s.Documents) list.Add(ConvertSnippet(doc));
        return list;
    }

    public async Task DeleteSnippetsAsync(string uid, string project, string? keepIndex = null)
    {
        if (db is null) return;
        var all = await GetSnippetsAsync(uid, project);
        var toDelete = all.Where(x => keepIndex == null || x.IndexId != keepIndex).ToList();
        if (toDelete.Count == 0) return;

        foreach (var chunk in toDelete.Chunk(100))
        {
            var batch = db.StartBatch();
            foreach (var x in chunk)
            {
                if (!string.IsNullOrEmpty(x.Id))
                    batch.Delete(db.Collection("snippets").Document(x.Id));
            }
            await batch.CommitAsync();
        }
    }

    public async Task<List<AdminAuditDocument>> GetAuditAsync(int limit = 15)
    {
        if (db is null) return [];
        var list = new List<AdminAuditDocument>();
        QuerySnapshot s;
        try
        {
            s = await db.Collection("adminAudit").OrderByDescending("createdUtc").Limit(limit).GetSnapshotAsync();
        }
        catch
        {
            s = await db.Collection("adminAudit").OrderByDescending("CreatedUtc").Limit(limit).GetSnapshotAsync();
        }
        foreach (var doc in s.Documents) list.Add(ConvertAudit(doc));
        return list;
    }

    public async Task AddAuditAsync(AdminAuditDocument x)
    {
        if (db is null) return;
        var id = string.IsNullOrEmpty(x.Id) ? NewId() : x.Id;
        var doc = db.Collection("adminAudit").Document(id);
        var createdTs = Timestamp.FromDateTime(x.CreatedUtc.Kind == DateTimeKind.Utc ? x.CreatedUtc : DateTime.SpecifyKind(x.CreatedUtc, DateTimeKind.Utc));
        var data = new Dictionary<string, object>
        {
            ["id"] = id,
            ["Id"] = id,
            ["adminUserId"] = x.AdminUserId,
            ["AdminUserId"] = x.AdminUserId,
            ["targetUserId"] = x.TargetUserId,
            ["TargetUserId"] = x.TargetUserId,
            ["action"] = x.Action,
            ["Action"] = x.Action,
            ["detail"] = x.Detail,
            ["Detail"] = x.Detail,
            ["createdUtc"] = createdTs,
            ["CreatedUtc"] = createdTs
        };
        await doc.SetAsync(data);
    }

    public async Task AddSearchHistoryAsync(SearchHistoryDocument entry)
    {
        if (db is null) return;
        var id = string.IsNullOrEmpty(entry.Id) ? NewId() : entry.Id;
        var doc = db.Collection("searchHistory").Document(id);
        var createdTs = Timestamp.FromDateTime(entry.CreatedUtc.Kind == DateTimeKind.Utc ? entry.CreatedUtc : DateTime.SpecifyKind(entry.CreatedUtc, DateTimeKind.Utc));
        var data = new Dictionary<string, object>
        {
            ["id"] = id,
            ["userId"] = entry.UserId,
            ["userEmail"] = entry.UserEmail,
            ["query"] = entry.Query,
            ["project"] = entry.Project,
            ["topPath"] = entry.TopPath,
            ["resultCount"] = entry.ResultCount,
            ["createdUtc"] = createdTs
        };
        await doc.SetAsync(data);
    }

    public async Task<List<SearchHistoryDocument>> GetSearchHistoryAsync(string? uid = null, int limit = 25)
    {
        if (db is null) return [];
        var list = new List<SearchHistoryDocument>();
        QuerySnapshot s;
        if (!string.IsNullOrWhiteSpace(uid))
        {
            s = await db.Collection("searchHistory").WhereEqualTo("userId", uid).GetSnapshotAsync();
            foreach (var doc in s.Documents) list.Add(ConvertSearchHistory(doc));
            return list.OrderByDescending(x => x.CreatedUtc).Take(limit).ToList();
        }
        s = await db.Collection("searchHistory").OrderByDescending("createdUtc").Limit(limit).GetSnapshotAsync();
        foreach (var doc in s.Documents) list.Add(ConvertSearchHistory(doc));
        return list;
    }

    public async Task<List<SnippetDocument>> GetActiveSnippetsAsync(string uid, string? project)
    {
        var projects = await GetProjectsAsync(uid);
        var ids = projects.Where(x => string.IsNullOrWhiteSpace(project) || x.Name == project).Select(x => x.IndexId).ToHashSet();
        return (await GetSnippetsAsync(uid)).Where(x => ids.Contains(x.IndexId)).ToList();
    }

    public static string NewId() => Guid.NewGuid().ToString("N");
    private static string ProjectKey(string uid, string name) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uid + "\0" + name)));

    private static string GetString(IReadOnlyDictionary<string, object> dict, string key1, string key2)
    {
        if (dict.TryGetValue(key1, out var v1) && v1 is not null) return v1.ToString() ?? "";
        if (dict.TryGetValue(key2, out var v2) && v2 is not null) return v2.ToString() ?? "";
        return "";
    }

    private static int GetInt(IReadOnlyDictionary<string, object> dict, string key1, string key2)
    {
        if (dict.TryGetValue(key1, out var v1) && v1 is not null) return Convert.ToInt32(v1);
        if (dict.TryGetValue(key2, out var v2) && v2 is not null) return Convert.ToInt32(v2);
        return 0;
    }

    private static bool GetBool(IReadOnlyDictionary<string, object> dict, string key1, string key2)
    {
        if (dict.TryGetValue(key1, out var v1) && v1 is not null) return Convert.ToBoolean(v1);
        if (dict.TryGetValue(key2, out var v2) && v2 is not null) return Convert.ToBoolean(v2);
        return false;
    }

    private static DateTime GetDate(IReadOnlyDictionary<string, object> dict, string key1, string key2)
    {
        if (dict.TryGetValue(key1, out var v1) && v1 is not null)
        {
            if (v1 is Timestamp ts) return ts.ToDateTime();
            if (v1 is DateTime dt) return dt;
            if (DateTime.TryParse(v1.ToString(), out var parsed)) return parsed;
        }
        if (dict.TryGetValue(key2, out var v2) && v2 is not null)
        {
            if (v2 is Timestamp ts) return ts.ToDateTime();
            if (v2 is DateTime dt) return dt;
            if (DateTime.TryParse(v2.ToString(), out var parsed)) return parsed;
        }
        return DateTime.UtcNow;
    }

    public static AccountDocument ConvertAccount(DocumentSnapshot s)
    {
        var dict = s.ToDictionary() ?? new Dictionary<string, object>();
        return new AccountDocument
        {
            Id = s.Id,
            Email = GetString(dict, "email", "Email"),
            NormalizedEmail = GetString(dict, "normalizedEmail", "NormalizedEmail"),
            PasswordHash = GetString(dict, "passwordHash", "PasswordHash"),
            Role = string.IsNullOrWhiteSpace(GetString(dict, "role", "Role")) ? "User" : GetString(dict, "role", "Role"),
            IsDisabled = GetBool(dict, "isDisabled", "IsDisabled"),
            CreatedUtc = GetDate(dict, "createdUtc", "CreatedUtc")
        };
    }

    public static ProjectIndexDocument ConvertProject(DocumentSnapshot s)
    {
        var dict = s.ToDictionary() ?? new Dictionary<string, object>();
        return new ProjectIndexDocument
        {
            Id = s.Id,
            UserId = GetString(dict, "userId", "UserId"),
            Name = GetString(dict, "name", "Name"),
            IndexId = GetString(dict, "indexId", "IndexId"),
            Files = GetInt(dict, "files", "Files"),
            Snippets = GetInt(dict, "snippets", "Snippets"),
            UpdatedUtc = GetDate(dict, "updatedUtc", "UpdatedUtc")
        };
    }

    public static SnippetDocument ConvertSnippet(DocumentSnapshot s)
    {
        var dict = s.ToDictionary() ?? new Dictionary<string, object>();
        float[]? embedding = null;
        if (dict.TryGetValue("embedding", out var ev) || dict.TryGetValue("Embedding", out ev))
        {
            if (ev is IEnumerable<object> list)
                embedding = list.Select(Convert.ToSingle).ToArray();
            else if (ev is float[] fa)
                embedding = fa;
            else if (ev is double[] da)
                embedding = da.Select(Convert.ToSingle).ToArray();
        }
        return new SnippetDocument
        {
            Id = s.Id,
            UserId = GetString(dict, "userId", "UserId"),
            IndexId = GetString(dict, "indexId", "IndexId"),
            Project = GetString(dict, "project", "Project"),
            FilePath = GetString(dict, "filePath", "FilePath"),
            StartLine = GetInt(dict, "startLine", "StartLine"),
            EndLine = GetInt(dict, "endLine", "EndLine"),
            Content = GetString(dict, "content", "Content"),
            Embedding = embedding
        };
    }

    public static AdminAuditDocument ConvertAudit(DocumentSnapshot s)
    {
        var dict = s.ToDictionary() ?? new Dictionary<string, object>();
        return new AdminAuditDocument
        {
            Id = s.Id,
            AdminUserId = GetString(dict, "adminUserId", "AdminUserId"),
            TargetUserId = GetString(dict, "targetUserId", "TargetUserId"),
            Action = GetString(dict, "action", "Action"),
            Detail = GetString(dict, "detail", "Detail"),
            CreatedUtc = GetDate(dict, "createdUtc", "CreatedUtc")
        };
    }

    public static SearchHistoryDocument ConvertSearchHistory(DocumentSnapshot s)
    {
        var dict = s.ToDictionary() ?? new Dictionary<string, object>();
        return new SearchHistoryDocument
        {
            Id = s.Id,
            UserId = GetString(dict, "userId", "UserId"),
            UserEmail = GetString(dict, "userEmail", "UserEmail"),
            Query = GetString(dict, "query", "Query"),
            Project = GetString(dict, "project", "Project"),
            TopPath = GetString(dict, "topPath", "TopPath"),
            ResultCount = GetInt(dict, "resultCount", "ResultCount"),
            CreatedUtc = GetDate(dict, "createdUtc", "CreatedUtc")
        };
    }
}

[FirestoreData]
public class AccountDocument
{
    [FirestoreDocumentId] public string Id { get; set; } = "";
    [FirestoreProperty] public string Email { get; set; } = "";
    [FirestoreProperty] public string NormalizedEmail { get; set; } = "";
    [FirestoreProperty] public string PasswordHash { get; set; } = "";
    [FirestoreProperty] public DateTime CreatedUtc { get; set; }
    [FirestoreProperty] public string Role { get; set; } = "User";
    [FirestoreProperty] public bool IsDisabled { get; set; }
}

[FirestoreData]
public class SnippetDocument
{
    [FirestoreDocumentId] public string Id { get; set; } = "";
    [FirestoreProperty] public string UserId { get; set; } = "";
    [FirestoreProperty] public string IndexId { get; set; } = "";
    [FirestoreProperty] public string Project { get; set; } = "";
    [FirestoreProperty] public string FilePath { get; set; } = "";
    [FirestoreProperty] public int StartLine { get; set; }
    [FirestoreProperty] public int EndLine { get; set; }
    [FirestoreProperty] public string Content { get; set; } = "";
    [FirestoreProperty] public float[]? Embedding { get; set; }
}

[FirestoreData]
public class ProjectIndexDocument
{
    [FirestoreDocumentId] public string Id { get; set; } = "";
    [FirestoreProperty] public string UserId { get; set; } = "";
    [FirestoreProperty] public string Name { get; set; } = "";
    [FirestoreProperty] public string IndexId { get; set; } = "";
    [FirestoreProperty] public int Files { get; set; }
    [FirestoreProperty] public int Snippets { get; set; }
    [FirestoreProperty] public DateTime UpdatedUtc { get; set; }
}

[FirestoreData]
public class AdminAuditDocument
{
    [FirestoreDocumentId] public string Id { get; set; } = "";
    [FirestoreProperty] public string AdminUserId { get; set; } = "";
    [FirestoreProperty] public string TargetUserId { get; set; } = "";
    [FirestoreProperty] public string Action { get; set; } = "";
    [FirestoreProperty] public string Detail { get; set; } = "";
    [FirestoreProperty] public DateTime CreatedUtc { get; set; }
}

[FirestoreData]
public class SearchHistoryDocument
{
    [FirestoreDocumentId] public string Id { get; set; } = "";
    [FirestoreProperty] public string UserId { get; set; } = "";
    [FirestoreProperty] public string UserEmail { get; set; } = "";
    [FirestoreProperty] public string Query { get; set; } = "";
    [FirestoreProperty] public string Project { get; set; } = "";
    [FirestoreProperty] public string TopPath { get; set; } = "";
    [FirestoreProperty] public int ResultCount { get; set; }
    [FirestoreProperty] public DateTime CreatedUtc { get; set; }
}

public sealed class DuplicateEmailException : Exception { }
public sealed record Account(string Id, string Email, string Role);
