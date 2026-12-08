# WebMCPSServer

Serwer MCP na .NET 10 do przeglądania publicznego WWW i GitHuba przez LLM. Udostępnia Streamable HTTP pod `/mcp`, transport stdio i 17 narzędzi. Strony statyczne odczytuje przez HTTP, a strony wymagające JavaScriptu renderuje na żądanie w Chromium przez Playwright.

Układ rozwiązania Visual Studio, rejestracja narzędzi MCP, transporty i manifest bazują na `02.LocalDevMCPServer`. Adapter przeglądarkowy znaleziony w TradingAgentApp to `src/Backend/TradingAgent.Infrastructure.WebResearch/ConfiguredSourceBrowserAdapter.cs`.

## Docker na Linux AMD64

Domyślny obraz `webmcpsserver:local` zawiera Chromium Headless Shell, sterownik Playwright, fonty i biblioteki systemowe. Kontener nazywa się `WebMCPSServer`. Docker wymaga małych liter w nazwie repozytorium obrazu. [Rozwiązywanie problemów z nazwami obrazów w Dockerze](https://github.com/docker/build-push-action/blob/master/TROUBLESHOOTING.md).

Przy pierwszym uruchomieniu skopiuj `.env.example` do `.env` i wpisz losowy token do `WEBMCP_ACCESS_TOKEN`. Na Linuksie możesz wygenerować go poleceniem `openssl rand -hex 32`. Uruchom z katalogu projektu:

```bash
docker compose up --build -d
docker compose ps
curl -fsS http://127.0.0.1:5057/health
```

Podłącz klienta MCP do `http://127.0.0.1:5057/mcp` z nagłówkiem `Authorization: Bearer <WEBMCP_ACCESS_TOKEN>`. Format przykładowej konfiguracji klienta jest w [mcp.http.example.json](mcp.http.example.json).

Compose domyślnie publikuje port tylko na loopback hosta. Opcje `WEBMCP_BIND_ADDRESS` i `WEBMCP_PORT` ustawiają adres i port publikowany na hoście. Klient na tej samej sieci Dockera może użyć `http://webmcp:8080/mcp`. Dla klienta na innej maszynie użyj reverse proxy z TLS lub zaufanego tunelu.

Kontener uruchamia się jako użytkownik bez uprawnień root. Dostarczony profil seccomp umożliwia Chromium pracę z włączonym sandboxem. Profil i jego licencja pochodzą z Playwright 1.61.0. [Dokumentacja Playwright](https://playwright.dev/dotnet/docs/docker#crawling-and-scraping) · [Profil źródłowy](https://github.com/microsoft/playwright/blob/v1.61.0/utils/docker/seccomp_profile.json).

Przy późniejszym uruchomieniu na 64-bitowym Raspberry Pi ustaw `WEBMCP_PLATFORM=linux/arm64`. Sandbox Chromium wymaga przestrzeni nazw użytkowników na hoście. Emulacja ARM64 przez QEMU w trybie użytkownika ogranicza te operacje. W razie potrzeby możesz wyłączyć renderowanie ustawieniem `WEBMCP_BROWSER_ENABLED=false`. [Ograniczenia QEMU](https://www.qemu.org/docs/master/user/main.html).

## Uruchomienie lokalne

```powershell
dotnet build WebMCPSServer.slnx -c Release
dotnet .\bin\Release\net10.0\WebMCPSServer.dll --transport=http
```

HTTP domyślnie słucha pod `http://127.0.0.1:5057/mcp`. Przy uruchomieniu lokalnym bez tokena dostęp mają klienci loopback. Własną konfigurację można podać zmiennymi środowiskowymi `WebMcp__...`. Użyj `--transport=stdio` z [mcp.stdio.example.json](mcp.stdio.example.json), aby klient sam uruchamiał proces i komunikował się przez standardowe wejście i wyjście.

Poza Dockerem renderowanie JavaScriptu jest domyślnie wyłączone. Aby włączyć je lokalnie, zainstaluj Chromium dla używanej wersji Playwright albo wskaż zgodną przeglądarkę Chromium przez `WebMcp__BrowserExecutablePath` i ustaw `WebMcp__BrowserEnabled=true`.

## Wyszukiwarki i GitHub

| Zmienna w Compose | Zmienna aplikacji | Zastosowanie |
|---|---|---|
| `SERPER_API_KEY` | `WebMcp__SerperApiKey` | Wyniki Google przez Serper. Bez klucza serwer próbuje odczytać publiczny HTML Google. |
| `BRAVE_API_KEY` | `WebMcp__BraveApiKey` | Brave Search. Klucz włącza Brave w wyszukiwaniu równoległym. |
| `GITHUB_TOKEN` | `WebMcp__GitHubToken` | Wymagany do wyszukiwania kodu. Pozostałe narzędzia GitHub obsługują publiczne repozytoria bez tokena, z limitami anonimowego API. |

DuckDuckGo działa bez klucza. HTML Google i DuckDuckGo może zwrócić stronę zgody, limit lub CAPTCHA. Wynik wyszukiwania równoległego zawiera stan każdej wyszukiwarki. Serper daje dostęp do wyników Google przez API zewnętrznego dostawcy. [Serper](https://serper.dev/) · [Brave Search API](https://api-dashboard.search.brave.com/documentation/services/web-search) · [GitHub REST Search](https://docs.github.com/en/rest/search/search).

Używaj tokena GitHub o zakresie odczytu potrzebnych repozytoriów. Klienci tego serwera korzystają ze wspólnego tokena i wspólnego katalogu pobrań.

`web_search_google_ai_mode` otwiera Google bezpośrednio w Chromium i przekazuje klientowi MCP widoczny tekst odpowiedzi oraz linki do źródeł. Wymaga włączonego renderowania przeglądarkowego. Jeżeli Google pokaże ekran zgody, logowania lub weryfikacji, narzędzie zwróci jego status i adres do otwarcia w przeglądarce. [Kontrakt narzędzia](AGENT_TOOLS.md#google-ai-mode)

## Pobrania

`web_download_url` zapisuje plik w nazwanym wolumenie Compose i zwraca `id`, `name`, `bytes` oraz `httpPath`. Pobierz plik z tego samego hosta HTTP, podając ten sam token, albo odczytuj porcje danych przez `web_read_download` po MCP. W stdio użyj odczytu po MCP.

Domyślne limity to 32 MiB na plik i 256 MiB na zapisane dane. Konfigurują je `WebMcp__MaxDownloadMiB` i `WebMcp__MaxStoredMiB`. Pliki pozostają w wolumenie po restarcie i wymagają okresowego czyszczenia przez operatora. W trybie lokalnym ścieżka `downloads` jest liczona od katalogu roboczego procesu, a `WebMcp__DownloadDirectory` pozwala podać katalog bezwzględny.

[Kontrakt narzędzi](AGENT_TOOLS.md) · [Manifest](AGENT_TOOL_MANIFEST.json)


### Profil Google AI Mode
Docker Compose przechowuje dedykowany profil Chromium w wolumenie google-ai-profile (/data/google-ai-profile). Poza Compose mozna ustawic WebMcp__GoogleAiModeProfileDirectory. Bez tej opcji profil pozostaje tymczasowy. Przegladarka jest zamykana po kazdym wywolaniu, ale trwale dane profilu pozostaja; pliki tymczasowe wywolania sa usuwane. Nie udostepniaj wolumenu innym instancjom serwera. Status challenge konczy probe bez automatycznych ponowien.
