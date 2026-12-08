# ServerBot

ASP.NET Core (.NET 10) service that listens for Telegram bot messages and uploaded form images across two channels (**`ipaja`** and **`itele`**) via webhook or long polling, extracts form details and fields from uploaded images using **Gemini**, persists both the image and extracted data separated by `channel` in PostgreSQL using **Entity Framework Core** (`serverbot_messages`), and exposes HTTP APIs for clients to filter messages by channel, inspect status, and mark each message as read.

## Supported Channels

- `ipaja` — Initial channel (existing messages and legacy `TELEGRAM_*` env vars default to `ipaja`).
- `itele` — Second channel.

Each channel has its own Telegram bot token, webhook URL, webhook secret, runtime mode (`webhook` or `polling`), and separated records in PostgreSQL (`channel` column on `serverbot_messages`).

## Message Status Lifecycle

- `AwaitingConfirmation` — Form image uploaded on Telegram and waiting for the user to review/confirm it.
- `Unread` — Plain text message or confirmed form ready to be consumed via the API.
- `Read` — Message marked as read by the client via `POST /messages/{id}/read` (or `PATCH /messages/{id}/read`).
- `Cancelled` — Form image cancelled on Telegram.

## Configuration (`.env`)

Copy `.env.example` to `.env` and fill in your values:

```env
# Channel 1: ipaja (initial channel)
TELEGRAM_IPAJA_BOT_TOKEN=your_ipaja_telegram_bot_token_here
TELEGRAM_IPAJA_WEBHOOK_URL=https://your-domain.example.com/bot/webhook/ipaja
TELEGRAM_IPAJA_WEBHOOK_SECRET=

# Channel 2: itele
TELEGRAM_ITELE_BOT_TOKEN=your_itele_telegram_bot_token_here
TELEGRAM_ITELE_WEBHOOK_URL=https://your-domain.example.com/bot/webhook/itele
TELEGRAM_ITELE_WEBHOOK_SECRET=

GEMINI_API_KEY=your_gemini_api_key_here
GEMINI_MODEL=gemini-3-flash-preview
GEMINI_TIMEOUT_SECONDS=60
ADMIN_SECRET_TOKEN=change_me_to_a_strong_secret_token
DB_HOST=localhost
DB_PORT=5432
DB_NAME=regagent
DB_USER=postgres
DB_PASSWORD=your_postgres_password_here
DB_SSL_MODE=Prefer
ASPNETCORE_URLS=http://localhost:9000
```

> If a bare domain is set for a channel's webhook URL (e.g. `https://bot.yourdomain.com`), `/bot/webhook/{channel}` is appended automatically. Legacy `TELEGRAM_BOT_TOKEN`, `TELEGRAM_WEBHOOK_URL`, and `TELEGRAM_WEBHOOK_SECRET` are still supported as fallbacks for `ipaja`.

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

ServerBot will be available at `http://localhost:9000` (override with `SERVERBOT_PORT`).

To build and run only the ServerBot container against an existing PostgreSQL database:

```bash
docker build -t serverbot .
docker run --rm -p 9000:9000 --env-file .env -e ASPNETCORE_URLS=http://+:9000 serverbot
```

## HTTP API Endpoints

### Messages (supports `?channel=ipaja` or `?channel=itele`)

- `GET /messages` — Return all messages with their `channel` and `status` (`Unread`, `Read`, `AwaitingConfirmation`, `Cancelled`). Supports optional `?channel=<ipaja|itele>`, `?status=<status>`, and `?limit=<1..1000>`.
- `GET /messages/{id}` — Get a single message by ID (e.g. `GET /messages/tg:ipaja:123456:42`).
- `GET /messages/unread?channel=ipaja` — List confirmed/ready messages with status `Unread` (oldest first), optionally filtered by channel.
- `GET /messages/read?channel=itele&limit=50` — List messages already marked as `Read`, optionally filtered by channel.
- `GET /messages/awaiting-confirmation?channel=ipaja` — List uploaded forms currently waiting for user confirmation on Telegram, optionally filtered by channel.
- `POST /messages/{id}/read` (or `PATCH /messages/{id}/read`) — Mark a message as `Read` and record `readAtUtc`.

### Bot Configuration & Webhooks

- `GET /bot/status` — Status of both channels (`ipaja` and `itele`).
- `GET /bot/{channel}/status` — Status of a single channel (`ipaja` or `itele`).
- `POST /bot/{channel}/token` *(Admin secret required)* — Set the bot token (and optionally `webhookUrl` / `webhookSecret`) for `ipaja` or `itele`, persisted to PostgreSQL (`serverbot_settings`).
- `POST /bot/token` *(Admin secret required)* — Backward-compatible token endpoint; accepts `{ "token": "...", "channel": "ipaja", "webhookUrl": "...", "webhookSecret": "..." }` (`channel` defaults to `ipaja`).
- `PUT /bot/{channel}/webhook` (or `POST /bot/{channel}/webhook-config`) *(Admin secret required)* — Configure `{ "webhookUrl": "...", "webhookSecret": "..." }` for `ipaja` or `itele`. Pass an empty `webhookUrl` to clear the webhook and switch to long polling.
- `POST /bot/{channel}/config` *(Admin secret required)* — Configure `token`, `webhookUrl`, and/or `webhookSecret` in a single request.
- `POST /bot/webhook/{channel}` — Telegram incoming webhook endpoint for `ipaja` or `itele`.
- `POST /bot/webhook` — Backward-compatible incoming webhook endpoint (routes to `ipaja`).

### Health

- `GET /health` (optional `?channel=ipaja` or `?channel=itele`) — PostgreSQL status, Telegram status for both channels, Gemini status, overall message counts, and per-channel counts.
