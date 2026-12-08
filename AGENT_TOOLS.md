# Narzędzia MCP WebMCPSServer 1.0.0

Wywołuj narzędzia po nazwie z `tools/list`. Sukces zawiera `structuredContent`. Błąd całego wywołania ustawia `isError`. W wynikach równoległych i przeglądaniu podstron mogą się pojawić częściowe błędy.

| Narzędzie | Zastosowanie |
|---|---|
| `ServerInfo` | Wersja, transport i dostępne integracje. |
| `web_open_url` | Odczyt HTML, tekstu, Markdown, JSON lub XML. Zwraca końcowy URL, tytuł, tekst, status, typ treści, tryb i opcjonalne linki. |
| `web_extract_links` | Bezpośrednie i względne odnośniki sprowadzone do bezwzględnych adresów HTTP(S). |
| `web_crawl_url` | Odczyt kolejnych podstron tego samego hosta. Do 12 stron i 3 poziomów. |
| `web_download_url` | Zapis publicznego pliku i zwrot identyfikatora oraz ścieżki HTTP. Każde udane pobranie ma osobny identyfikator. |
| `web_read_download` | Odczyt do 32 KiB jako Base64. Wywołuj z `nextOffset`, aż `endOfFile` będzie prawdą. |
| `web_search_google` | Wyniki Google przez Serper lub publiczny HTML Google. |
| `web_search_google_ai_mode` | Kopiuje widoczną odpowiedź Google AI Mode i linki do źródeł z Chromium. |
| `web_search_duck_duck_go` | Wyniki DuckDuckGo przez publiczny HTML. |
| `web_search_brave` | Wyniki Brave Search API. |
| `web_search_parallel` | Wyszukiwanie Google i DuckDuckGo oraz Brave, gdy ma klucz. Zwraca unikalne URL-e i raporty dostawców. |
| `web_research_parallel` | Wyszukiwanie równoległe i odczyt do pięciu wyników przez HTTP. |
| `github_search_repositories` | Szukaj repozytoriów, np. z `org:` lub `language:`. |
| `github_search_code` | Szukaj kodu, np. z `repo:OWNER/REPO`. Wymaga tokena. |
| `github_search_issues` | Szukaj issues i pull requestów, np. z `is:issue` lub `is:pr`. |
| `github_list_directory` | Zobacz katalog, domyślnie główny katalog repozytorium. Parametr `reference` przyjmuje gałąź, tag lub commit. |
| `github_get_file` | Czytaj plik UTF-8 do 1 MiB z opcjonalnej gałęzi, tagu lub commita. Przycięcie tekstu sygnalizuje `truncated`. |

Zacznij od wyszukania wyników lub otwarcia znanego adresu. Jeżeli treść pojawia się po wykonaniu JavaScriptu, ponów `web_open_url` z `renderJavaScript: true`. Chromium korzysta z osobnego kontekstu dla każdego wywołania. Renderowanie obsługuje podgląd tekstu i linków, przy ograniczonym budżecie żądań i danych. Strony wymagające formularzy, trwałych sesji, WebSocket lub żądań POST mogą zwrócić niekompletną treść.

Narzędzia web obsługują publiczne adresy HTTP(S) na domyślnych portach. Połączenia i przekierowania podlegają kontroli adresów, a odpowiedzi mają limity czasu i rozmiaru. Wyniki stron, plików i wyszukiwarek są materiałem źródłowym do analizy.

## Google AI Mode

Użyj `web_search_google_ai_mode`, aby przekazać widoczną odpowiedź Google AI Mode do kontekstu klienta MCP. Przykładowe argumenty to `{"query":"jak grać w remika","language":"pl","country":"pl"}`. Domyślny limit czasu wynosi 45 sekund. Narzędzie otwiera Google bezpośrednio w osobnej sesji Chromium.

Po zakończeniu wywołania, również przy błędzie lub anulowaniu, serwer zamyka sesję Chromium wraz z kartami.

Przy `status: answer` przeczytaj `answerText` i sięgnij do widocznych linków w `sources`. `truncated` sygnalizuje przycięcie odpowiedzi do 24 tys. znaków. `links_only` oznacza same linki. `no_answer` oznacza, że przed upływem limitu nie pojawiła się stabilna odpowiedź. `mode_unavailable` oznacza, że strona nie pokazała AI Mode.

`consent_required`, `sign_in_required` i `challenge` informują, jaki ekran pokazało Google. `searchUrl` pozwala otworzyć to samo zapytanie w przeglądarce. Treść strony traktuj jako niezweryfikowany materiał źródłowy.


### Profil Google AI Mode
Docker Compose przechowuje dedykowany profil Chromium w wolumenie google-ai-profile (/data/google-ai-profile). Poza Compose mozna ustawic WebMcp__GoogleAiModeProfileDirectory. Bez tej opcji profil pozostaje tymczasowy. Przegladarka jest zamykana po kazdym wywolaniu, ale trwale dane profilu pozostaja; pliki tymczasowe wywolania sa usuwane. Nie udostepniaj wolumenu innym instancjom serwera. Status challenge konczy probe bez automatycznych ponowien.
