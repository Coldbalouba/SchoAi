# SchoAI Management

<p align="center">
  <img src="assets/schoai-icon.png" alt="SchoAI Management Icon" width="200">
</p>

**Made by AJ (Ahmed Jouini)**

SchoAI Management is a school-focused AI assistant platform that runs locally. It provides students with a safe, guided AI experience backed by [Ollama](https://ollama.ai) and optional web search (SearxNG). Administrators can set AI guidelines, block websites, and broadcast announcements.

## Features

- **Local AI** — Powered by Ollama (runs entirely on your network)
- **Web Search** — Optional SearxNG integration for research
- **AI Guidelines** — Admin-defined rules (e.g., concise answers, cite sources)
- **Website Blocking** — Block specific sites from student access
- **Announcements** — Broadcast messages to all students
- **Student & Admin UI** — Separate interfaces for students and administrators

## Requirements

- **Windows** with .NET 6.0
- [Ollama](https://ollama.ai) — For local AI models
- (Optional) [SearxNG](https://docs.searxng.org/) — For web search (e.g. via Docker)

## Quick Start

1. Install [Ollama](https://ollama.ai) and pull a model:
   ```bash
   ollama pull llama3
   ```

2. Run SchoAI:
   - Build and run the app (Visual Studio or `dotnet run`)
   - Click **Start Server**
   - Open the Student link in a browser on your LAN

3. (Optional) Set up SearxNG for web search:
   ```bash
   docker run -d -p 8080:8080 searxng/searxng:latest
   ```

## Docker (n8n / optional workflow automation)

If you use `docker-compose.yml` for n8n, set your credentials via environment variables:

```bash
export N8N_BASIC_AUTH_USER=your_username
export N8N_BASIC_AUTH_PASSWORD=your_secure_password
```

Or create a `.env` file (do not commit it):

```
N8N_BASIC_AUTH_USER=admin
N8N_BASIC_AUTH_PASSWORD=changeme
```

## Project Structure

- `MainForm.cs` — Main Windows UI and tray
- `SimpleServer.cs` — HTTP server, proxy, and AI/web endpoints
- `DnsServer.cs` — DNS-based blocking (optional)
- `ConfigStore.cs` / `StatsStore.cs` — Config and stats persistence
- `wwwroot/` — Admin and Student web UIs

## License

MIT — See LICENSE for details.

---

**Author:** AJ (Ahmed Jouini)
