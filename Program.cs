using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using FirebaseAdmin;
using Google.Apis.Auth.OAuth2;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);
var keyDirectory = Path.Combine(builder.Environment.ContentRootPath, "App_Data", "keys");
Directory.CreateDirectory(keyDirectory);
builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(keyDirectory)).SetApplicationName("CodeSense");
builder.Services.AddRazorPages();

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
{
    options.Cookie.Name = "CodeSense.Auth";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    options.ExpireTimeSpan = TimeSpan.FromDays(14);
    options.SlidingExpiration = true;
    options.Events.OnRedirectToLogin = context =>
    {
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return context.Response.WriteAsJsonAsync(new { error = "Sign in to continue." });
        }
        context.Response.Redirect("/");
        return Task.CompletedTask;
    };
    options.Events.OnRedirectToAccessDenied = context =>
    {
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return context.Response.WriteAsJsonAsync(new { error = "Access denied." });
        }
        context.Response.Redirect("/");
        return Task.CompletedTask;
    };
});

builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
    options.AddPolicy("AdminOnly", policy => policy.RequireRole("Admin"));
});

builder.Services.AddSingleton<IPasswordHasher<Account>, PasswordHasher<Account>>();
builder.Services.AddRateLimiter(options => options.AddPolicy("auth", context =>
    RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ =>
        new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(5),
            QueueLimit = 0,
            AutoReplenishment = true
        })));

var firebaseProjectId = builder.Configuration["FIREBASE_PROJECT_ID"] ?? "codesense-8e9df";
var firebaseCredentialJson = builder.Configuration["FIREBASE_SERVICE_ACCOUNT_JSON"];

var localCredentialPath = Path.Combine(builder.Environment.ContentRootPath, "App_Data", "firebase-service-account.json");
var userProfileCredentialPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "codesense", "firebase-service-account.json");

var firebaseCredentialPath = builder.Configuration["GOOGLE_APPLICATION_CREDENTIALS"];
if (string.IsNullOrWhiteSpace(firebaseCredentialPath) || !File.Exists(firebaseCredentialPath))
{
    if (File.Exists(localCredentialPath))
        firebaseCredentialPath = localCredentialPath;
    else if (File.Exists(userProfileCredentialPath))
        firebaseCredentialPath = userProfileCredentialPath;
    else
        firebaseCredentialPath = localCredentialPath;
}

var databaseAvailable = false;
var store = new FirebaseStore(firebaseProjectId, firebaseCredentialPath, firebaseCredentialJson);

if (store.IsAvailable)
{
    try
    {
        if (FirebaseApp.DefaultInstance is null)
        {
            var credential = !string.IsNullOrWhiteSpace(firebaseCredentialJson)
                ? CredentialFactory.FromJson<ServiceAccountCredential>(firebaseCredentialJson).ToGoogleCredential()
                : CredentialFactory.FromFile<ServiceAccountCredential>(firebaseCredentialPath).ToGoogleCredential();
            FirebaseApp.Create(new AppOptions { Credential = credential, ProjectId = firebaseProjectId });
        }
        databaseAvailable = true;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Firebase startup check failed ({ex.GetType().Name}): {ex.Message}");
    }
}
else
{
    Console.Error.WriteLine($"Firebase store unavailable: {store.ErrorMessage}");
}

var modelDir = Path.Combine(builder.Environment.ContentRootPath, "Models");
using var embedder = new MiniLmEmbedder(Path.Combine(modelDir, "model.onnx"), Path.Combine(modelDir, "vocab.txt"));
var passwords = new PasswordHasher<Account>();

var app = builder.Build();

app.UseRouting();
app.UseAuthentication();
app.Use(async (context, next) =>
{
    if (context.User.Identity?.IsAuthenticated != true && IsDirectLocalRequest(context))
    {
        var localIdentity = new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "local-workspace"),
            new Claim(ClaimTypes.Name, "Local workspace"),
            new Claim(ClaimTypes.Role, "User"),
            new Claim("codesense:local", "true")
        }, "CodeSenseLocal");
        context.User = new ClaimsPrincipal(localIdentity);
    }
    await next();
});
app.UseAuthorization();

app.UseStaticFiles();

app.Use(async (context, next) =>
{
    if (!databaseAvailable && context.Request.Path.StartsWithSegments("/api") &&
        !string.Equals(context.Request.Path.Value, "/api/health", StringComparison.OrdinalIgnoreCase))
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsJsonAsync(new { error = "Firebase is unavailable. Database-backed CodeSense features are temporarily disabled.", code = "database_unavailable" });
        return;
    }

    try
    {
        await next();
    }
    catch (Grpc.Core.RpcException ex) when (context.Request.Path.StartsWithSegments("/api") && !context.Response.HasStarted)
    {
        Console.Error.WriteLine($"Firestore RPC error ({ex.StatusCode}): {ex.Message}");
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsJsonAsync(new { error = "Firestore is currently unreachable. Check your network connection and Firebase configuration.", code = "database_unavailable" });
    }
});

app.Use(async (context, next) =>
{
    if (context.User.Identity?.IsAuthenticated == true && context.User.FindFirstValue("codesense:local") != "true" && databaseAvailable)
    {
        var idText = UserId(context.User);
        if (string.IsNullOrWhiteSpace(idText))
        {
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            context.User = new ClaimsPrincipal(new ClaimsIdentity());
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
        }
        else
        {
            var account = await store.GetUserAsync(idText);
            if (account is null || account.IsDisabled)
            {
                await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                context.User = new ClaimsPrincipal(new ClaimsIdentity());
                if (context.Request.Path.StartsWithSegments("/api"))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
            }
            else if (context.User.FindFirstValue(ClaimTypes.Role) != account.Role)
            {
                var identity = new ClaimsIdentity(context.User.Claims.Where(c => c.Type != ClaimTypes.Role), CookieAuthenticationDefaults.AuthenticationScheme, ClaimTypes.Name, ClaimTypes.Role);
                identity.AddClaim(new Claim(ClaimTypes.Role, account.Role));
                context.User = new ClaimsPrincipal(identity);
            }
        }
    }
    await next();
});

app.UseRateLimiter();

app.MapGet("/api/auth/me", (ClaimsPrincipal user) => user.Identity?.IsAuthenticated == true
    ? Results.Json(new { authenticated = true, id = UserId(user), email = user.Identity.Name, role = user.FindFirstValue(ClaimTypes.Role) ?? "User" })
    : Results.Json(new { authenticated = false })).AllowAnonymous();

app.MapPost("/api/auth/register", async (RegisterRequest input, HttpContext http) =>
{
    var email = (input.Email ?? "").Trim();
    var password = input.Password ?? "";
    if (email.Length is < 5 or > 254 || !System.Net.Mail.MailAddress.TryCreate(email, out var address) || !string.Equals(address.Address, email, StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest(new { error = "Enter a valid email address." });
    if (password.Length < 8 || password.Length > 256) return Results.BadRequest(new { error = "Use a password between 8 and 256 characters." });
    var normalized = email.ToUpperInvariant();
    var account = new AccountDocument { Id = FirebaseStore.NewId(), Email = email, NormalizedEmail = normalized, CreatedUtc = DateTime.UtcNow, Role = "User" };
    account.PasswordHash = passwords.HashPassword(new Account(account.Id, email, account.Role), password);
    if (!await store.CreateUserAsync(account)) return Results.Conflict(new { error = "An account with this email already exists. Sign in instead." });

    if (await store.ClaimFirstAdminAsync(account.Id))
    {
        account.Role = "Admin";
        await store.UpdateUserRoleAsync(account.Id, "Admin");
    }
    await SignIn(http, account.Id, email, account.Role);
    return Results.Json(new { authenticated = true, id = account.Id, email, role = account.Role });
}).AllowAnonymous().RequireRateLimiting("auth");

app.MapPost("/api/auth/login", async (LoginRequest input, HttpContext http) =>
{
    var email = (input.Email ?? "").Trim();
    var password = input.Password ?? "";
    if (email.Length > 254 || password.Length is 0 or > 256) return Results.Unauthorized();
    var normalized = email.ToUpperInvariant();
    var account = await store.GetUserByEmailAsync(normalized);
    if (account is null || account.IsDisabled || passwords.VerifyHashedPassword(new Account(account.Id, account.Email, account.Role), account.PasswordHash, password) == PasswordVerificationResult.Failed)
        return Results.Json(new { error = "Email or password is incorrect." }, statusCode: 401);
    await SignIn(http, account.Id, account.Email, account.Role);
    return Results.Json(new { authenticated = true, id = account.Id, email = account.Email, role = account.Role });
}).AllowAnonymous().RequireRateLimiting("auth");

app.MapPost("/api/auth/logout", async (HttpContext http) => { await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme); return Results.Ok(new { authenticated = false }); }).AllowAnonymous();

app.MapPost("/api/auth/firebase", async (FirebaseAuthRequest input, HttpContext http) =>
{
    var idToken = (input.IdToken ?? "").Trim();
    if (string.IsNullOrWhiteSpace(idToken))
        return Results.BadRequest(new { error = "Missing Firebase ID token." });

    try
    {
        var decoded = await FirebaseAdmin.Auth.FirebaseAuth.DefaultInstance.VerifyIdTokenAsync(idToken);
        var email = decoded.Claims.TryGetValue("email", out var em) ? em?.ToString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(email))
        {
            var fbUser = await FirebaseAdmin.Auth.FirebaseAuth.DefaultInstance.GetUserAsync(decoded.Uid);
            email = fbUser.Email ?? "";
        }
        email = email.Trim();
        if (string.IsNullOrWhiteSpace(email))
            return Results.BadRequest(new { error = "Firebase account must include an email address." });

        var normalized = email.ToUpperInvariant();
        var account = await store.GetUserByEmailAsync(normalized);
        if (account is null)
        {
            account = new AccountDocument
            {
                Id = decoded.Uid,
                Email = email,
                NormalizedEmail = normalized,
                PasswordHash = "",
                CreatedUtc = DateTime.UtcNow,
                Role = "User"
            };
            await store.CreateUserAsync(account);
            if (await store.ClaimFirstAdminAsync(account.Id))
            {
                account.Role = "Admin";
                await store.UpdateUserRoleAsync(account.Id, "Admin");
            }
        }
        if (account.IsDisabled)
            return Results.Json(new { error = "This account has been suspended." }, statusCode: 403);

        await SignIn(http, account.Id, account.Email, account.Role);
        return Results.Json(new { authenticated = true, id = account.Id, email = account.Email, role = account.Role });
    }
    catch (Exception ex) when (ex is FirebaseAdmin.Auth.FirebaseAuthException or ArgumentException or Newtonsoft.Json.JsonException)
    {
        Console.Error.WriteLine($"Firebase token verification failed ({ex.GetType().Name}): {ex.Message}");
        return Results.Json(new { error = "Firebase authentication failed." }, statusCode: 401);
    }
}).AllowAnonymous().RequireRateLimiting("auth");

app.MapGet("/api/status", async (ClaimsPrincipal user) =>
{
    var userId = UserId(user);
    var projects = await store.GetProjectsAsync(userId);
    return Results.Json(new { snippets = projects.Sum(x => x.Snippets), projects = projects.Count, semanticReady = embedder.Ready });
});

app.MapGet("/api/projects", async (ClaimsPrincipal user) =>
{
    var userId = UserId(user);
    var projects = await store.GetProjectsAsync(userId);
    return Results.Json(projects.Select(x => new { name = x.Name, snippets = x.Snippets }));
});

var allowedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".cs", ".js", ".ts", ".tsx", ".jsx", ".py", ".java", ".go", ".rs", ".php", ".html", ".css", ".json", ".sql", ".md", ".xml", ".yml", ".yaml", ".txt" };
var indexingLocks = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.OrdinalIgnoreCase);

async Task<(int Files, int Snippets)> IndexCodeFilesAsync(string userId, string project, IAsyncEnumerable<CodeFile> files)
{
    var lockKey = $"{userId}:{project}";
    var gate = indexingLocks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
    await gate.WaitAsync();
    try
    {
        var current = await store.GetProjectAsync(userId, project);
        if (current is not null)
            await store.DeleteSnippetsAsync(userId, project);
        var indexId = FirebaseStore.NewId();
        var batch = new List<SnippetDocument>(256);
        var fileCount = 0;
        var snippetCount = 0;
        async Task FlushBatchAsync()
        {
            if (batch.Count == 0) return;
            await store.AddSnippetsAsync(batch);
            batch.Clear();
        }
        await foreach (var file in files)
        {
            fileCount++;
            var lines = file.Content.Replace("\r\n", "\n").Split('\n');
            for (var start = 0; start < lines.Length; start += 40)
            {
                var block = string.Join('\n', lines.Skip(start).Take(40));
                if (string.IsNullOrWhiteSpace(block)) continue;
                float[]? vector = null;
                if (embedder.Ready) { try { vector = embedder.Embed(block); } catch (Exception ex) { Console.Error.WriteLine($"Embed error: {ex.Message}"); } }
                batch.Add(new SnippetDocument
                {
                    Id = FirebaseStore.NewId(),
                    UserId = userId,
                    IndexId = indexId,
                    Project = project,
                    FilePath = file.Path,
                    StartLine = start + 1,
                    EndLine = Math.Min(start + 40, lines.Length),
                    Content = block,
                    Embedding = vector
                });
                snippetCount++;
                if (batch.Count >= 256) await FlushBatchAsync();
            }
        }
        await FlushBatchAsync();
        if (fileCount == 0) { await store.DeleteSnippetsAsync(userId, project); return (0, 0); }
        await store.SaveProjectAsync(new ProjectIndexDocument { Id = FirebaseStore.NewId(), UserId = userId, Name = project, IndexId = indexId, Files = fileCount, Snippets = snippetCount, UpdatedUtc = DateTime.UtcNow });
        await store.DeleteSnippetsAsync(userId, project, indexId);
        return (fileCount, snippetCount);
    }
    finally { gate.Release(); }
}

app.MapPost("/api/index", async (IFormFile archive, ClaimsPrincipal user) =>
{
    if (archive is null || archive.Length == 0) return Results.BadRequest(new { error = "Choose a non-empty ZIP file." });
    if (!Path.GetExtension(archive.FileName).Equals(".zip", StringComparison.OrdinalIgnoreCase)) return Results.BadRequest(new { error = "Upload a .zip archive." });
    var project = Path.GetFileNameWithoutExtension(archive.FileName);
    async IAsyncEnumerable<CodeFile> ReadZipAsync()
    {
        using var zip = new ZipArchive(archive.OpenReadStream(), ZipArchiveMode.Read);
        foreach (var entry in zip.Entries)
        {
            var ext = Path.GetExtension(entry.FullName);
            if (entry.FullName.EndsWith('/') || !allowedExtensions.Contains(ext) || entry.Length > 1_000_000 || entry.FullName.Split('/').Any(s => s == "..")) continue;
            string text; try { using var reader = new StreamReader(entry.Open()); text = await reader.ReadToEndAsync(); } catch { continue; }
            yield return new CodeFile(entry.FullName.Replace('\\', '/'), text);
        }
    }
    try
    {
        var result = await IndexCodeFilesAsync(UserId(user), project, ReadZipAsync());
        return Results.Json(new { project, snippets = result.Snippets, semantic = embedder.Ready, message = $"Indexed {result.Snippets} code snippets from {project}." });
    }
    catch (InvalidDataException) { return Results.BadRequest(new { error = "That ZIP file could not be opened." }); }
}).DisableAntiforgery();

app.MapPost("/api/index-path", async (HttpContext http, [FromForm] string path, ClaimsPrincipal user) =>
{
    if (!IsDirectLocalRequest(http)) return Results.StatusCode(StatusCodes.Status403Forbidden);
    if (!IsSameOrigin(http)) return Results.StatusCode(StatusCodes.Status403Forbidden);
    if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path.Trim().Trim('"'))) return Results.BadRequest(new { error = "Enter the full path to a project folder on this computer." });
    string root; try { root = Path.GetFullPath(path.Trim().Trim('"')); } catch { return Results.BadRequest(new { error = "That folder path is invalid." }); }
    if (!Directory.Exists(root)) return Results.BadRequest(new { error = "Folder not found. Check the path and try again." });
    var project = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
    if (string.IsNullOrWhiteSpace(project)) project = root;
    var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".git", ".vs", "bin", "obj", "node_modules", "dist", "build", ".next", "vendor", "packages", "target", "coverage" };
    var sourceFiles = Walk(root, excluded).Where(file => allowedExtensions.Contains(Path.GetExtension(file))).Take(2000).ToArray();
    if (sourceFiles.Length == 0) return Results.BadRequest(new { error = "No supported source files were found in that folder." });
    async IAsyncEnumerable<CodeFile> ReadFolderAsync()
    {
        foreach (var file in sourceFiles)
        {
            string text;
            try
            {
                if (new FileInfo(file).Length > 1_000_000 || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                text = await File.ReadAllTextAsync(file);
            }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            yield return new CodeFile(Path.GetRelativePath(root, file).Replace('\\', '/'), text);
        }
    }
    var result = await IndexCodeFilesAsync(UserId(user), project, ReadFolderAsync());
    if (result.Files == 0) return Results.BadRequest(new { error = "The server could not read any supported source files in that folder." });
    return Results.Json(new { project, snippets = result.Snippets, files = result.Files, semantic = embedder.Ready, message = $"Indexed {result.Snippets} snippets from {result.Files} files in {project}." });
}).DisableAntiforgery();

app.MapPost("/api/index-upload", async (HttpContext http, ClaimsPrincipal user) =>
{
    var form = await http.Request.ReadFormAsync();
    var files = form.Files;
    var projectName = form["projectName"].ToString();
    if (!IsSameOrigin(http)) return Results.StatusCode(StatusCodes.Status403Forbidden);
    if (files.Count == 0) return Results.BadRequest(new { error = "Choose a folder or one or more source files." });
    if (files.Count > 2000) return Results.BadRequest(new { error = "This selection contains over 2,000 files. Choose a smaller project." });
    if (files.Sum(f => f.Length) > 25_000_000) return Results.BadRequest(new { error = "Selected files exceed the 25 MB limit. Choose a smaller project." });
    var project = Path.GetFileName(projectName.Trim());
    project = new string(project.Where(ch => !Path.GetInvalidFileNameChars().Contains(ch)).ToArray());
    if (string.IsNullOrWhiteSpace(project)) return Results.BadRequest(new { error = "Enter a valid project name." });
    async IAsyncEnumerable<CodeFile> ReadUploadsAsync()
    {
        foreach (var file in files)
        {
            if (file.Length == 0 || file.Length > 1_000_000) continue;
            var parts = file.FileName.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).Where(part => part != "." && part != ".." && !part.Contains(':')).ToArray();
            if (parts.Length == 0 || !allowedExtensions.Contains(Path.GetExtension(parts[^1]))) continue;
            var relativePath = string.Join('/', parts.Skip(parts.Length > 1 ? 1 : 0));
            string text; try { using var reader = new StreamReader(file.OpenReadStream()); text = await reader.ReadToEndAsync(); } catch { continue; }
            yield return new CodeFile(relativePath, text);
        }
    }
    var result = await IndexCodeFilesAsync(UserId(user), project, ReadUploadsAsync());
    if (result.Files == 0) return Results.BadRequest(new { error = "No supported source files were found in this selection." });
    return Results.Json(new { project, snippets = result.Snippets, files = result.Files, semantic = embedder.Ready, message = $"Indexed {result.Snippets} snippets from {result.Files} uploaded files in {project}." });
}).DisableAntiforgery();

app.MapGet("/api/search", async (string q, string? project, ClaimsPrincipal user) =>
{
    if (string.IsNullOrWhiteSpace(q)) return Results.Json(Array.Empty<object>());
    var userId = UserId(user);
    var snippets = await store.GetActiveSnippetsAsync(userId, project);
    if (snippets.Count == 0) return Results.Json(Array.Empty<object>());

    float[]? queryVector = null;
    if (embedder.Ready)
    {
        try { queryVector = embedder.Embed(q.Trim()); }
        catch (Exception ex) { Console.Error.WriteLine($"Query embed error: {ex.Message}"); }
    }

    var terms = SearchHelpers.ExtractSearchTerms(q);
    var results = new List<SearchHit>();

    foreach (var snippet in snippets)
    {
        var lexical = SearchHelpers.ComputeLexicalScore(snippet.FilePath, snippet.Content, terms);
        var semantic = queryVector is not null && snippet.Embedding is not null
            ? Cosine(queryVector, snippet.Embedding)
            : 0f;

        bool isRelevant;
        if (queryVector is not null && snippet.Embedding is not null)
        {
            // Vector embedding is active: filter out background noise
            // Semantic >= 0.28 is a strong semantic match
            // Semantic >= 0.20 when there are lexical hits
            // Or strong lexical match (keywords found in code/filepath)
            isRelevant = (semantic >= 0.28f) ||
                         (semantic >= 0.20f && lexical > 0f) ||
                         (lexical >= 1.5f);
        }
        else
        {
            isRelevant = lexical > 0f;
        }

        if (!isRelevant) continue;

        float score;
        if (queryVector is not null && snippet.Embedding is not null)
        {
            var semWeight = Math.Max(0f, semantic);
            var lexWeight = Math.Min(lexical / 12.0f, 1.0f);
            score = (semWeight * 0.65f) + (lexWeight * 0.35f);
        }
        else
        {
            score = lexical;
        }

        results.Add(new SearchHit(snippet.Project, snippet.FilePath, snippet.StartLine, snippet.EndLine, snippet.Content, score, semantic));
    }

    if (results.Count == 0) return Results.Json(Array.Empty<object>());

    var ranked = results.OrderByDescending(x => x.score).ToList();
    var asksForDocs = Regex.IsMatch(q,
        @"\b(readme|doc|docs|documentation|setup|install|guide|markdown)\b",
        RegexOptions.IgnoreCase);
    var asksForImplementation = Regex.IsMatch(q,
        @"\b(where|file|files|line|lines|method|function|class|route|endpoint|implemented|implementation|handled|loaded|saved|save|store|stored|write|written|commit|registered|registration|login|authentication|auth|limit|limited|enforced|checked)\b",
        RegexOptions.IgnoreCase);
    var asksForFrontend = Regex.IsMatch(q,
        @"\b(ui|page|button|form|stylesheet|styles?|styling|css|html|browser|interface|component|front[ -]?end)\b",
        RegexOptions.IgnoreCase);
    var asksForStyles = Regex.IsMatch(q,
        @"\b(stylesheet|styles?|styling|css)\b",
        RegexOptions.IgnoreCase);
    if (asksForFrontend)
    {
        // Frontend questions should resolve to the UI files when present, even if
        // a backend upload route happens to contain more of the query keywords.
        var frontendExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".html", ".js", ".jsx", ".ts", ".tsx", ".razor", ".cshtml", ".vue", ".svelte"
        };
        if (asksForStyles) frontendExtensions.Add(".css");
        var frontendMatches = ranked
            .Where(x => frontendExtensions.Contains(Path.GetExtension(x.path)))
            .ToList();
        if (asksForStyles)
        {
            var styleMatches = frontendMatches
                .Where(x => Path.GetExtension(x.path).Equals(".css", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (styleMatches.Count > 0) frontendMatches = styleMatches;
        }
        if (frontendMatches.Count > 0) ranked = frontendMatches;
    }
    if (asksForImplementation || (!asksForDocs && !asksForFrontend))
    {
        var sourceMatches = ranked
            .Where(x => !Path.GetExtension(x.path).Equals(".md", StringComparison.OrdinalIgnoreCase)
                     && !Path.GetExtension(x.path).Equals(".txt", StringComparison.OrdinalIgnoreCase)
                     && (asksForFrontend || (!Path.GetExtension(x.path).Equals(".html", StringComparison.OrdinalIgnoreCase)
                                          && !Path.GetExtension(x.path).Equals(".css", StringComparison.OrdinalIgnoreCase))))
            .ToList();
        if (sourceMatches.Count > 0) ranked = sourceMatches;
    }

    var topScore = ranked[0].score;
    // Don't dump irrelevant files: if top match is strong, cut off low-scoring tail
    var filtered = ranked
        .Where(x => x.score >= Math.Max(0.18f, topScore * 0.50f))
        .Take(1)
        .ToList();

    try
    {
        await store.AddSearchHistoryAsync(new SearchHistoryDocument
        {
            Id = FirebaseStore.NewId(),
            UserId = userId,
            UserEmail = user.Identity?.Name ?? "",
            Query = q.Trim(),
            Project = project ?? "",
            TopPath = filtered.FirstOrDefault()?.path ?? "",
            ResultCount = filtered.Count,
            CreatedUtc = DateTime.UtcNow
        });
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Search history write failed: {ex.Message}");
    }

    return Results.Json(filtered);
});

RoleEndpoints.Map(app, store);

app.MapGet("/api/health", async (HttpContext context) =>
{
    if (!databaseAvailable)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsJsonAsync(new { app = "online", database = "unavailable" });
        return;
    }

    try
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(3));
        await store.PingAsync().WaitAsync(cts.Token);
        context.Response.StatusCode = StatusCodes.Status200OK;
        await context.Response.WriteAsJsonAsync(new { app = "online", database = "connected" });
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Health check Firestore ping failed ({ex.GetType().Name}): {ex.Message}");
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsJsonAsync(new { app = "online", database = "unreachable" });
    }
}).AllowAnonymous();

app.MapFallbackToFile("index.html").AllowAnonymous();

app.Run();

static string UserId(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";

static bool IsDirectLocalRequest(HttpContext context)
{
    if (context.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip)) return false;
    if (context.Request.Headers.ContainsKey("X-Forwarded-For") || context.Request.Headers.ContainsKey("Forwarded")) return false;
    var host = context.Request.Host.Host;
    return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1" || host == "::1";
}

static bool IsSameOrigin(HttpContext context)
{
    var origin = context.Request.Headers.Origin.ToString();
    if (string.IsNullOrWhiteSpace(origin)) return true;
    var scheme = context.Request.Headers["X-Forwarded-Proto"].FirstOrDefault();
    if (string.IsNullOrWhiteSpace(scheme)) scheme = context.Request.Scheme;
    return string.Equals(origin, $"{scheme}://{context.Request.Host}", StringComparison.OrdinalIgnoreCase);
}

static Task SignIn(HttpContext http, string id, string email, string role)
{
    var claims = new[]
    {
        new Claim(ClaimTypes.NameIdentifier, id),
        new Claim(ClaimTypes.Name, email),
        new Claim(ClaimTypes.Role, role)
    };
    var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme, ClaimTypes.Name, ClaimTypes.Role);
    return http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity), new AuthenticationProperties { IsPersistent = true, AllowRefresh = true });
}

static IEnumerable<string> Walk(string directory, HashSet<string> excluded)
{
    string[] files; try { files = Directory.GetFiles(directory); } catch { files = []; }
    foreach (var file in files) yield return file;
    string[] folders; try { folders = Directory.GetDirectories(directory); } catch { folders = []; }
    foreach (var folder in folders)
    {
        var name = Path.GetFileName(folder);
        if (name.StartsWith('.') || excluded.Contains(name) || name.Equals("App_Data", StringComparison.OrdinalIgnoreCase) || name.Equals("Models", StringComparison.OrdinalIgnoreCase)) continue;
        try { if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) continue; } catch { continue; }
        foreach (var file in Walk(folder, excluded)) yield return file;
    }
}

static float Cosine(float[] a, float[] b)
{
    if (a.Length != b.Length || a.Length == 0) return 0;
    double dot = 0, aa = 0, bb = 0;
    for (var i = 0; i < a.Length; i++) { dot += a[i] * b[i]; aa += a[i] * a[i]; bb += b[i] * b[i]; }
    return aa == 0 || bb == 0 ? 0 : (float)(dot / Math.Sqrt(aa * bb));
}

static class SearchHelpers
{
    public static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "about", "above", "after", "again", "against", "all", "am", "an", "and", "any", "are", "aren't",
        "as", "at", "be", "because", "been", "before", "being", "below", "between", "both", "but", "by",
        "can", "can't", "cannot", "could", "couldn't", "did", "didn't", "do", "does", "doesn't", "doing",
        "don't", "down", "during", "each", "few", "for", "from", "further", "had", "hadn't", "has", "hasn't",
        "have", "haven't", "having", "he", "he'd", "he'll", "he's", "her", "here", "here's", "hers",
        "herself", "him", "himself", "his", "how", "how's", "i", "i'd", "i'll", "i'm", "i've", "if", "in",
        "into", "is", "isn't", "it", "it's", "its", "itself", "let's", "me", "more", "most", "mustn't", "my",
        "myself", "no", "nor", "not", "of", "off", "on", "once", "only", "or", "other", "ought", "our",
        "ours", "ourselves", "out", "over", "own", "same", "shan't", "she", "she'd", "she'll", "she's",
        "should", "shouldn't", "so", "some", "such", "than", "that", "that's", "the", "their", "theirs",
        "them", "themselves", "then", "there", "there's", "these", "they", "they'd", "they'll", "they're",
        "they've", "this", "those", "through", "to", "too", "under", "until", "up", "very", "was", "wasn't",
        "we", "we'd", "we'll", "we're", "we've", "were", "weren't", "what", "what's", "when", "when's",
        "where", "where's", "which", "while", "who", "who's", "whom", "why", "why's", "with", "won't",
        "would", "wouldn't", "you", "you'd", "you'll", "you're", "you've", "your", "yours", "yourself",
        "yourselves", "part", "parts", "show", "give", "tell", "find", "code", "file", "files", "project",
        "located", "here", "wherever", "isnt", "wasnt"
    };

    public static string[] ExtractSearchTerms(string query)
    {
        var raw = Regex.Matches(query.ToLowerInvariant(), @"[a-z0-9_]+")
                       .Select(m => m.Value)
                       .Where(t => t.Length > 1)
                       .Distinct()
                       .ToArray();
        var filtered = raw.Where(t => !StopWords.Contains(t)).ToArray();
        return filtered.Length > 0 ? filtered : raw;
    }

    public static float ComputeLexicalScore(string filePath, string content, string[] terms)
    {
        if (terms.Length == 0) return 0f;
        float score = 0f;
        var lowerPath = filePath.ToLowerInvariant();
        var lowerContent = content.ToLowerInvariant();
        foreach (var term in terms)
        {
            if (lowerPath.Contains(term)) score += 3.0f;

            int exactWord = Regex.Matches(lowerContent, @"\b" + Regex.Escape(term) + @"\b").Count;
            score += exactWord * 2.0f;

            if (term.Length >= 4)
            {
                int total = 0, i = 0;
                while ((i = lowerContent.IndexOf(term, i, StringComparison.Ordinal)) >= 0) { total++; i += term.Length; }
                int compound = Math.Max(0, total - exactWord);
                score += compound * 1.0f;
            }

            if (term == "authentication")
            {
                if (lowerPath.Contains("auth")) score += 2.0f;
                int authMatches = Regex.Matches(lowerContent, @"\bauth\b").Count;
                score += authMatches * 1.5f;
            }
            else if (term == "login")
            {
                if (lowerPath.Contains("signin")) score += 2.0f;
                int signinMatches = Regex.Matches(lowerContent, @"\bsignin\b").Count;
                score += signinMatches * 1.5f;
            }
        }
        return score;
    }
}

record CodeFile(string Path, string Content);
record SearchHit(string project, string path, int startLine, int endLine, string content, float score, float semanticScore);
record RegisterRequest(string? Email, string? Password);
record LoginRequest(string? Email, string? Password);
record FirebaseAuthRequest(string? IdToken);

sealed class MiniLmEmbedder : IDisposable
{
    private readonly string modelPath;
    private readonly string vocabPath;
    private InferenceSession? session;
    private Dictionary<string, int>? vocab;

    public bool Ready
    {
        get
        {
            EnsureLoaded();
            return session is not null && vocab is not null;
        }
    }

    public IEnumerable<string> Inputs { get { EnsureLoaded(); return session?.InputMetadata.Keys ?? Enumerable.Empty<string>(); } }
    public IEnumerable<string> Outputs { get { EnsureLoaded(); return session?.OutputMetadata.Keys ?? Enumerable.Empty<string>(); } }

    public MiniLmEmbedder(string model, string vocabFile)
    {
        modelPath = model;
        vocabPath = vocabFile;
    }

    private void EnsureLoaded()
    {
        if (session is not null && vocab is not null) return;
        if (!File.Exists(modelPath) || new FileInfo(modelPath).Length < 1_000_000 || !File.Exists(vocabPath)) return;
        try
        {
            vocab = File.ReadLines(vocabPath).Select((x, i) => (x, i)).ToDictionary(x => x.x, x => x.i, StringComparer.Ordinal);
            session = new InferenceSession(modelPath);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to load ONNX model ({ex.GetType().Name}): {ex.Message}");
            session = null;
            vocab = null;
        }
    }

    public float[] Embed(string text)
    {
        EnsureLoaded();
        if (session is null || vocab is null) throw new InvalidOperationException("Embedding model files are missing or could not be loaded.");
        const int max = 128;
        var ids = new List<long> { vocab.TryGetValue("[CLS]", out var cls) ? cls : 101 };
        foreach (Match match in Regex.Matches(text.ToLowerInvariant(), @"[a-z0-9]+|[^\s\w]"))
        {
            var token = match.Value;
            if (vocab.TryGetValue(token, out var id)) { ids.Add(id); continue; }
            var pieces = new List<int>(); var start = 0; var ok = true;
            while (start < token.Length)
            {
                var found = -1; var end = token.Length;
                while (end > start) { var piece = (start == 0 ? "" : "##") + token[start..end]; if (vocab.TryGetValue(piece, out var p)) { found = p; break; } end--; }
                if (found < 0) { ok = false; break; }
                pieces.Add(found); start = end;
            }
            if (ok) ids.AddRange(pieces.Select(p => (long)p)); else ids.Add(vocab.TryGetValue("[UNK]", out var unk) ? unk : 100);
            if (ids.Count >= max - 1) break;
        }
        ids.Add(vocab.TryGetValue("[SEP]", out var sep) ? sep : 102);
        var input = new long[max]; var mask = new long[max]; var type = new long[max];
        for (var i = 0; i < ids.Count && i < max; i++) { input[i] = ids[i]; mask[i] = 1; }

        var values = new List<NamedOnnxValue>();
        if (session.InputMetadata.ContainsKey("input_ids"))
            values.Add(NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(input, new[] { 1, max })));
        if (session.InputMetadata.ContainsKey("attention_mask"))
            values.Add(NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(mask, new[] { 1, max })));
        if (session.InputMetadata.ContainsKey("token_type_ids"))
            values.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(type, new[] { 1, max })));

        using var output = session.Run(values);
        var tensor = output.First().AsTensor<float>();
        var shape = tensor.Dimensions.ToArray();
        var size = shape[^1];
        var seq = shape.Length == 3 ? shape[^2] : 1;
        var result = new float[size];
        if (shape.Length == 3)
        {
            for (var s = 0; s < Math.Min(seq, ids.Count); s++)
                for (var d = 0; d < size; d++)
                    result[d] += tensor[0, s, d] / ids.Count;
        }
        else
        {
            for (var d = 0; d < size; d++) result[d] = tensor[0, d];
        }
        var norm = Math.Sqrt(result.Sum(x => (double)x * x));
        if (norm > 0)
        {
            for (var i = 0; i < size; i++) result[i] /= (float)norm;
        }
        return result;
    }

    public void Dispose() => session?.Dispose();
}
