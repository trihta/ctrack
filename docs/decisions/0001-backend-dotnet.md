# 0001 Backend in .NET 10
Date: 2026-12-21 · Status: accepted

Context: Need a robust, typed backend that runs on a small VM and supports Google and Microsoft Entra sign-in well.
Options: Go (lightest, simple), .NET (mature, best Entra support, rich framework), Rust (safest, slowest to build a CRUD app).
Decision: .NET 10 (LTS) with ASP.NET Core minimal APIs, Npgsql, ASP.NET Core Identity for admin accounts.
Consequences: ~80–150 MB per service; first-class OpenID Connect and Identity; one language across API, admin and worker.
