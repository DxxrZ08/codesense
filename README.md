# CodeSense

CodeSense is an ASP.NET Core (`.NET 10`) semantic code search web application. Google Cloud Firestore is the only database, and ONNX Runtime generates code and query embeddings locally in-process.

## Tech Stack

### Frontend
- **HTML5, CSS3, and Vanilla JavaScript** (`wwwroot/index.html`, `wwwroot/dashboard.html`, `wwwroot/admin.html`, `wwwroot/css/site.css`)
- **Razor Pages** (`Pages/`) for standard ASP.NET Core page scaffolding

### Backend
- **.NET 10 (`net10.0`)** & **ASP.NET Core** (Minimal APIs, Static Files, Razor Pages) running on **Kestrel**
- **`Program.cs`** — App startup, cookie auth, rate limiting, indexing pipelines, hybrid semantic + lexical search, and health/status APIs
- **`RoleEndpoints.cs`** — User dashboard (`/dashboard`, `/api/dashboard`) and admin panel (`/admin`, `/api/admin/*`) endpoints
- **`FirebaseStore.cs`** — Firestore persistence layer

### AI / Semantic Search (Local)
- **ONNX Runtime (`Microsoft.ML.OnnxRuntime`)** — Runs `Models/model.onnx` with `Models/vocab.txt` (`MiniLmEmbedder`) locally with zero external AI API calls
- **Hybrid Ranking** — Combines cosine similarity on ONNX embeddings (65%) with lexical/filename scoring (35%) and query-intent filtering (frontend/CSS vs. backend code vs. docs), with lexical fallback if the model is unavailable

### Database (Google Cloud Firestore)
- **Packages:** `Google.Cloud.Firestore` and `FirebaseAdmin`
- **Collections:**
  - `users` & `userEmails` — Accounts, roles, and disabled status
  - `appState` — Tracks the first-admin assignment
  - `projects` & `snippets` — Indexed project metadata, 40-line code snippets, and embedding vectors
  - `searchHistory` — Per-user search queries, top matched file, result count, and timestamps
  - `adminAudit` — Audit trail of admin role and account status changes

### Authentication & Security
- **HTTP-only Cookie Auth (`CodeSense.Auth`)** with `SameSite=Lax` and Data Protection keys persisted in `App_Data/keys/`
- **PBKDF2 Password Hashing** (`IPasswordHasher<Account>`)
- **Role-Based Access Control** (`User` and `Admin` roles, `AdminOnly` policy, last-active-admin protection)
- **Rate Limiting** (`10` requests per `5` minutes on `/api/auth/register` and `/api/auth/login`)
- **Loopback Local-Workspace Identity** — Requests from `127.0.0.1` without a session cookie automatically use a local `User` identity for local indexing/search

## Firebase setup

This project uses Firebase project `codesense-8e9df`. Create a Firestore database in the Firebase console. Create a service-account JSON key from **Project settings → Service accounts** and keep it outside this repository.

By default, the app reads the key from `%USERPROFILE%\.config\codesense\firebase-service-account.json`. To use another location, set the `GOOGLE_APPLICATION_CREDENTIALS` environment variable. `FIREBASE_PROJECT_ID` can override the project ID.

PowerShell example:

```powershell
$env:GOOGLE_APPLICATION_CREDENTIALS = 'C:\path\to\firebase-service-account.json'
$env:FIREBASE_PROJECT_ID = 'codesense-8e9df'
```

## Run locally

Requirements: .NET 10 SDK and a Firebase service-account key with Firestore access.

```powershell
dotnet restore
dotnet run --project 'D:\.net sem-5r\codesense\CodeSense.csproj' --no-launch-profile --urls http://127.0.0.1:5000
```

Open `http://127.0.0.1:5000`. Create an account with a password of at least 8 characters. The first account is an **Admin**; later accounts are **Users** by default. Sign-in, sign-out, account roles, and disabled status are stored in Firestore.

## Indexing

Choose a local folder path or upload a project folder / multiple source files. Local path indexing is limited to loopback and reads files directly on the server. Uploads are limited to 2,000 files and 25 MB total. A hosted server cannot read a visitor's local disk.

Supported files include C#, JavaScript, TypeScript, Python, Java, Go, Rust, PHP, HTML, CSS, JSON, SQL, Markdown, XML, and YAML. Generated/dependency folders are skipped. Source is split into 40-line snippets; local ONNX embeddings are used when the model is available, with lexical matching as fallback.

The user dashboard is `/dashboard`; the admin page is `/admin`. Admin operations are recorded in Firestore, and the last active admin cannot be demoted or suspended.

`App_Data/codesense.db` is retained as a local backup only; it is not connected to the app. MongoDB is no longer used.

NuGet packages: `FirebaseAdmin`, `Google.Cloud.Firestore`, and `Microsoft.ML.OnnxRuntime`.
