# ServerBot

ASP.NET Core (.NET 10) service that listens for Telegram bot messages and uploaded form images via webhook or long polling, extracts form details and fields from uploaded images using **Gemini**, persists both the image and extracted data in PostgreSQL using **Entity Framework Core** (`serverbot_messages`), and exposes HTTP APIs for clients to fetch messages with their status and mark each message as read.

## Message Status Lifecycle

- `AwaitingConfirmation` — Form image uploaded on Telegram and waiting for the user to review/confirm it.
- `Unread` — Plain text message or confirmed form ready to be consumed via the API.
- `Read` — Message marked as read by the client via `POST /messages/{id}/read` (or `PATCH /messages/{id}/read`).
- `Cancelled` — Form image cancelled on Telegram.

## Configuration (`.env`)

Copy `.env.example` to `.env` (already created locally) and fill in your values:

```env
TELEGRAM_BOT_TOKEN=your_telegram_bot_token_here
GEMINI_API_KEY=your_gemini_api_key_here
GEMINI_MODEL=gemini-3-flash-preview
GEMINI_TIMEOUT_SECONDS=60
TELEGRAM_WEBHOOK_URL=https://your-domain.example.com
TELEGRAM_WEBHOOK_SECRET=
ADMIN_SECRET_TOKEN=change_me_to_a_strong_secret_token
DB_HOST=localhost
DB_PORT=5432
DB_NAME=regagent
DB_USER=postgres
DB_PASSWORD=your_postgres_password_here
DB_SSL_MODE=Prefer
ASPNETCORE_URLS=http://localhost:5080
```

## Database & EF Core Migrations

Pending migrations in `Data/Migrations` are applied **automatically on startup** via `db.Database.MigrateAsync()` in `DatabaseService` before background workers start.

To manage schema changes from the CLI (using the local `.NET 10` `dotnet-ef` tool in `dotnet-tools.json`):

```bash
# Restore local tools (first time on a new machine)
dotnet tool restore

# Create a new migration after changing ServerBotDbContext or entities
dotnet tool run dotnet-ef migrations add <MigrationName> --output-dir Data/Migrations

# Apply migrations manually
dotnet tool run dotnet-ef database update
```

## Run

```bash
dotnet run
```

## Run with Docker

Using Docker Compose (starts both PostgreSQL and ServerBot, auto-applying EF Core migrations on startup):

```bash
docker compose up --build
```

ServerBot will be available at `http://localhost:5080` (override with `SERVERBOT_PORT`).

To build and run only the ServerBot container against an existing PostgreSQL database:

```bash
docker build -t serverbot .
docker run --rm -p 5080:8080 --env-file .env -e ASPNETCORE_URLS=http://+:8080 serverbot
```

## HTTP API Endpoints

- `GET /messages` — Return all messages with their `status` (`Unread`, `Read`, `AwaitingConfirmation`, `Cancelled`). Supports optional `?status=<status>` and `?limit=<1..1000>` query parameters.
- `GET /messages/{id}` — Get a single message by ID (e.g. `GET /messages/tg:123456:42`).
- `GET /messages/unread` — List confirmed/ready messages with status `Unread` (oldest first).
- `GET /messages/read?limit=50` — List messages already marked as `Read`.
- `GET /messages/awaiting-confirmation` — List uploaded forms currently waiting for user confirmation on Telegram.
- `POST /messages/{id}/read` (or `PATCH /messages/{id}/read`) — Mark a message as `Read` and record `readAtUtc`.
- `GET /health` — PostgreSQL status, Telegram status, Gemini status, and message counts by status.
