# Software Factory v2

**Software Factory to system, który koordynuje pracę agentów AI od opisu celu projektu po uruchomienie aplikacji na Dev i Stage.** Operator tworzy projekt w panelu lub z wiersza poleceń, opisuje oczekiwany rezultat i uruchamia pracę. Agenci opracowują wymagania, planują sprinty, piszą kod i testy oraz sprawdzają zmiany. Silnik nadzoruje wykonanie, zapisuje wyniki i scala zaakceptowany kod.

[Instalacja na Ubuntu](install.md) · [Panel sterowania](control-panel/README.md) · [Architektura](#architektura-fabryki) · [Zespół agentów](#zespół-agentów) · [Grafana](observability/README.md)

## Centrum operacyjne

![Panel Software Factory z mapą komunikacji agentów, zużyciem tokenów, kosztami i postępem projektu](docs/images/centrum-operacyjne.png)

*Przykładowe dane z lokalnego panelu. QA sprawdza zadanie przekazane przez Frontend Developera, a Developer pracuje nad innym zadaniem.*

W lewym menu i tabeli projektów widać **postęp prac**. Panel dzieli liczbę ukończonych zadań i rozwiązanych błędów przez łączną liczbę zadań i błędów na Kanbanie. W pokazanym przykładzie 11 z 17 zadań oraz 11 z 12 błędów daje **22/29 = 75,9%**. Stan uruchomienia aplikacji jest widoczny osobno w kolumnie „Aplikacja”.

## Rozwijanie istniejącego kodu z ZIP

1. Wybierz **Nowy projekt**, podaj nazwę i opisz, co ma się zmienić w aplikacji. Dołącz ZIP ze źródłami. Możesz użyć archiwum pobranego z fabryki lub przygotowanego we własnym repozytorium.
2. Wybierz **Utwórz projekt**, aby zapisać kod i cel na później. Jeśli chcesz od razu rozpocząć analizę, zaznacz **Uruchom fabrykę od razu po utworzeniu projektu**, potwierdź zgodę na wykonanie kodu i użycie modeli, a następnie wybierz **Utwórz i uruchom**.
3. Po starcie BA sprawdza istniejące funkcje, reguły i testy. Wynik z odniesieniami do plików znajdziesz w sekcji **Analiza zaimportowanego kodu**. Następnie BA opracowuje wymagania docelowe, a Architekt planuje zadania potrzebne do osiągnięcia celu.
4. Agenci wprowadzają zmiany, wykonują testy i przegląd kodu. W panelu jakości można sprawdzić wyniki Snyk dla zależności i kodu źródłowego, jeśli skanowanie jest włączone. Fabryka weryfikuje uruchomienie na Stage i Dev. Błędy wykryte przez QA i podczas weryfikacji wydania trafiają na Kanban.

**Przygotowanie ZIP.** Limit wynosi 50 MiB przed rozpakowaniem, 200 MiB po rozpakowaniu, 32 MiB na plik i 10 000 wpisów. Import tworzy nowy projekt. Fabryka pomija m.in. własną historię, poprzedni cel, katalogi `.git`, `node_modules`, `bin`, `obj` oraz pliki `.env`. Archiwa zaszyfrowane i dowiązania są odrzucane.

**Przesyłaj wyłącznie zaufany kod.** Usuń hasła, klucze i dane klientów również z plików źródłowych. Filtr nazw nie wykrywa sekretów w treści. Po uruchomieniu fabryka może wykonywać skrypty projektu i przekazywać kod dostawcom modeli oraz do Snyk.

## Architektura fabryki

Do tego samego silnika prowadzą dwie drogi. W panelu operator wysyła polecenie do API, które uruchamia proces CLI. Z terminala można wywołać CLI bezpośrednio. W obu przypadkach silnik korzysta z tych samych plików projektu.

```mermaid
flowchart TD
    Panel["Panel · React i TypeScript"] --> API["API panelu · ASP.NET Core"]
    API --> CLI["Factory CLI"]
    Terminal["Terminal operatora"] --> CLI
    CLI --> Engine["Orkiestrator · C# / .NET 10"]
    Engine <--> State[("Stan projektu i historia")]
    Engine <--> Team["AgentCoordinator"]
    Team <--> Pi["Procesy Pi RPC i modele AI"]
    Engine --> Work["Katalogi prób i podgląd QA"]
    Work --> Gate{"Testy, QA i przegląd"}
    Gate -->|Poprawki| Engine
    Gate -->|Akceptacja| Merge["Integracja zmian"]
    Merge -->|Pozostałe zadania| Engine
    Merge -->|Zakres ukończony| Release["Regresja i weryfikacja planu usług"]
    Release -->|Po akceptacji| Runtime["Stage i Dev"]
    State -.->|Blokada sprintu| Fix["Monitor Self Fix"]
    Fix -.->|Decyzja o naprawie| Engine
    State -.-> Collector["Kolektor obserwowalności"]
    Collector --> PG[("PostgreSQL")] --> Grafana["Grafana"]
```

**[Interaktywny przewodnik po architekturze](docs/architektura.html)** zawiera mapę komponentów, opis dziesięciu ról i przykładowe przebiegi zadania. Po sklonowaniu repozytorium otwórz plik w przeglądarce. Działa offline i pozwala zapisać dokumentację jako PDF.

### Jak agenci współpracują

1. **Decyzje i plan.** Analityk biznesowy (BA) określa wymagania i kryteria akceptacji. Architekt konsultuje z nim decyzje biznesowe, a następnie dzieli pracę na zadania, określa zależności i przydziela pliki.
2. **Praca równoległa.** Developer i Frontend Developer korzystają ze wspólnej puli do pięciu miejsc na projekt. Każda próba ma osobny katalog. Po przekazaniu zadania do QA zwalnia się miejsce dla dewelopera, ale pliki pozostają zarezerwowane do końca weryfikacji i integracji.
3. **Kontrola jakości.** QA sprawdza kryteria i zapisuje wyniki scenariuszy, w tym testów Playwright. W projekcie działa jedno stanowisko QA. Reviewer niezależnie ocenia zmiany. Code Quality interpretuje wyniki narzędzi analitycznych, jeśli analiza jest włączona.
4. **Wydanie i nadzór.** Deployer przygotowuje plan usług i skrypty. Po weryfikacji host uruchamia środowiska i sprawdza ich gotowość przez HTTP. Log Analyst analizuje wybrane zdarzenia z działających usług. Automatyczny przebieg nie publikuje na produkcji.
5. **Obsługa blokad.** Self Fix analizuje awarie fabryki i proponuje poprawki do weryfikacji. Jeśli zmiany wymaga kod tworzonej aplikacji, przekazuje sprawę do Architekta i BA.

**Długie plany projektu.** Gdy model osiągnie limit długości odpowiedzi podczas tworzenia pierwszego planu, silnik od razu poprosi Architekta o zarys z zależnościami i poleceniami testów końcowych. Następnie Architekt opisze po trzy zadania. Jeśli odpowiedź znów okaże się za długa, silnik zmniejszy partię do dwóch zadań, a potem do jednego. Każda część korzysta z tej samej decyzji BA.

Sprawdzone partie trafiają do `.factory/planning-parts.json`. Przy wznowieniu BA potwierdza zgodność zarysu z wymaganiami. Zmiana celu lub kontekstu planowania unieważnia zapis. Jeśli nawet jedno zadanie przekroczy limit, ukończone partie pozostaną dostępne do wznowienia. Pierwszy sprint może ruszyć dopiero po walidacji całego planu.

### Gdzie szukać w kodzie

| Obszar | Punkt wejścia |
|---|---|
| Panel i kolejka poleceń | [Interfejs React](control-panel/web/src/main.tsx) · [CommandQueue](control-panel/Api/CommandQueue.cs) |
| Uruchomienie i sprinty | [Factory CLI](factory/orchestrator/SoftwareFactory.Cli/Program.cs) · [FactorySprints](factory/orchestrator/SoftwareFactory.Core/FactorySprints.cs) |
| Role i komunikacja | [Instrukcje agentów](factory/agents/) · [AgentCoordinator](factory/orchestrator/SoftwareFactory.Core/AgentCoordinator.cs) · [PiAgentRunner](factory/orchestrator/SoftwareFactory.Core/PiAgentRunner.cs) |
| Równoległość i integracja | [ProjectTaskPipeline](factory/orchestrator/SoftwareFactory.Core/ProjectTaskPipeline.cs) · [WorkspaceManager](factory/orchestrator/SoftwareFactory.Core/WorkspaceManager.cs) |
| Naprawy i obserwowalność | [Self Fix](factory/self-fix/README.md) · [Kolektor i Grafana](observability/README.md) |

Silnik przechowuje cel w `factory/projects/<projekt>/goal.md`, bieżący stan w `.factory/state.json` i zdarzenia w `.factory/history/events.jsonl` w katalogu projektu. Kopie robocze trafiają do `factory/workspaces/<projekt>/`. Osobna baza PostgreSQL przechowuje metadane dla Grafany.

Preferowany zestaw technologii tworzonych aplikacji to **ASP.NET Core, React, TypeScript i Vite**. Poprzednia wersja w `../SoftwareFactory` pozostaje niezależna.

## Najprostszy sposób: create → goal.md → start

Otwórz PowerShell:

```powershell
cd C:\RepoSD\SD.SoftwareFactory\SoftwareFactory.v2

.\create moj-projekt
notepad .\factory\projects\moj-projekt\goal.md
# Zastąp cały szablon swoim celem i zapisz plik.

.\start moj-projekt
```

`start` obejmuje zgodę na zużycie tokenów, wykonywanie kodu, research sieciowy i lokalne uruchomienie. W tej fabryce `factory/factory.json` ustawia `allowUnattendedStart: true`, więc `start` nie pyta o zgodę. Ustaw `false`, by przywrócić pytanie (jednorazowe `--allow-exec` nadal je pomija). Nie trzeba osobno uruchamiać `plan` i `run`. Fabryka pracuje automatycznie w ograniczonych sprintach: porcje MVP, a następnie potrzebne poprawki QA/Reviewera.

Przykładowa zawartość `goal.md`:

```markdown
Zbuduj małą aplikację do zarządzania zadaniami dla jednej osoby.
Backend C# / ASP.NET Core .NET 10, frontend React i TypeScript.
Funkcje: lista, dodawanie, oznaczanie jako wykonane i usuwanie.
Dane w pamięci backendu, bez bazy danych i logowania. Tylko lokalne użycie.
Waliduj pusty tytuł i pokazuj czytelne błędy oraz stan ładowania.
Dodaj rzeczywiste testy backendu i frontendu oraz instrukcję uruchomienia.
Priorytetem jest działające, proste MVP bez zbędnych bibliotek.
```

Na Linux/macOS:

```sh
./factory.sh create moj-projekt
# Edytuj factory/projects/moj-projekt/goal.md
./factory.sh start moj-projekt
```

Możesz też używać wspólnego launchera:

```powershell
.\factory create moj-projekt
.\factory start moj-projekt
.\factory status moj-projekt
.\factory history moj-projekt --agent ba --tail 10
```

Launchery nie wymagają dodania niczego do PATH. W PowerShell używaj np. `.\start`, a nie gołego `start`, który jest aliasem systemowym. Skróty wyznaczają wersję źródeł przez `factory/cli-bootstrap.mjs` (Node), budują CLI tylko przy zmianie źródeł do osobnego `.artifacts/factory-cli/<hash>/`, a potem uruchamiają gotowy DLL przez dotnet. Nie kompilują każdej komendy do wspólnego `bin/Debug`. Projekt można pominąć w komendzie `start`, gdy bieżący katalog znajduje się wewnątrz danego projektu (wywołaj launcher ścieżką lub użyj CLI).

## Co wykonuje start

```text
aktualny goal.md
       ↓
BA: research podobnych aplikacji i kontekst biznesowy
       ↓
Architect: architektura, kontrakty, zadania i zależności
       ↓
Developerzy w osobnych workspace’ach (niezależne zadania równolegle)
       ↓
host build/test → QA → host build/test → Reviewer
       ↓
integracja plików → końcowa weryfikacja całego projektu
       ↓
Code Quality Engine: Roslyn + dowody testów + Snyk → raport CodeQuality
       ↓
Wdrożeniowiec: skrypty uruchomienia i testowania + instrukcja
       ↓
host: build/test + skończone próby wrapperów start/stop → Reviewer → integracja → ponowne próby
       ↓
osobny supervisor aplikacji → sprawdza HTTP → pokazuje adresy/logi → LogAnalyst zgłasza uzasadnione bugi
```

Domyślnie po przygotowaniu aplikacji `start` uruchamia **osobny proces supervisora**. Na Windows dostaje on własne okno konsoli; na Linux działa w osobnej sesji `setsid`, z logiem w pliku. Terminal fabryki wraca do PowerShell/shell **dopiero po potwierdzeniu HTTP READY wszystkich usług** i można wpisywać kolejne komendy. Sam handshake `starting` nie kończy już komendy `start`/`launch` sukcesem. CLI czeka w granicach zadeklarowanych limitów startu usług; przy awarii zwraca niezerowy kod i ścieżkę do `console.log`, zamiast raportować sukces uruchomienia. Gotowa aplikacja nadal działa w osobnym procesie. HTTP READY jest obserwacją gotowości endpointów, nie gwarancją braku późniejszych awarii.

**Ctrl+C w oknie aplikacji albo `factory stop <projekt>` zatrzymuje jej własne usługi.** `start --foreground` zachowuje dawny tryb: ta sama konsola czeka do Ctrl+C. Nie jest to usługa systemowa, wdrożenie produkcyjne ani restart po restarcie komputera. Dla aplikacji uruchomionej STARĄ wersją fabryki użyj najpierw Ctrl+C w jej starym terminalu; nowego supervisora/agenta nie można dołączyć wstecznie do tamtej sesji.

Po udanym przygotowaniu powstaną:

```text
scripts/start.ps1       # samodzielny lokalny start w PowerShell
scripts/test.ps1        # build i testy w PowerShell
scripts/start.sh        # lokalny start w Bash
scripts/test.sh         # build i testy w Bash
scripts/verify-launch.mjs # skończone próby rzeczywistych wrapperów na bieżącym OS
docs/run.md            # wymagania, adresy, komendy i ograniczenia
```

Wdrożeniowiec dopasowuje je do faktycznie wygenerowanej aplikacji. Host uruchamia bezpośrednie komendy usług z planu wdrożenia, a nie odłącza skryptów w tle. Waliduje loopback, odrzuca zajęte porty, czeka na rzeczywiste odpowiedzi HTTP 2xx, zapisuje PID-y i logi. Samo HTTP 2xx oznacza gotowość endpointu, nie pełną poprawność aplikacji.

Dla ASP.NET Core z PostgreSQL Wdrożeniowiec może zadeklarować `deployment.postgres` z nazwą `connectionStringEnv` (`ConnectionStrings__…`) i wersją `majorVersion` (15–18). Fabryka uruchamia własny kontener na wolnym porcie `127.0.0.1`; aplikacja dostaje dynamiczny connection string, nie potrzeba stałego portu ani hasła w planie. Wymagany jest Docker w trybie kontenerów Linux.

- **Aplikacja nadzorowana przez fabrykę** dostaje osobny, nazwany wolumen Docker na projekt. `factory stop` zatrzymuje i usuwa kontener, ale nie wolumen. Następne uruchomienie montuje ten sam wolumen. Nazwa wolumenu i identyfikator kontenera są w zdarzeniu `app.postgres.ready`, bez hasła. Prywatne metadane pod `FACTORY_ROOT/.secrets/postgres/` są potrzebne przy wznowieniu; na Windows są chronione DPAPI bieżącego użytkownika, na Unix uprawnieniami właściciela. Nie kasuj ich ani wolumenów `sf-pg-data-*`. Zniknięcie istniejącego wolumenu lub zmiana głównej wersji PostgreSQL blokuje start zamiast tworzyć pustą bazę. Trwały wolumen nie zastępuje kopii zapasowej.
- **Bezpośrednie próby usług i diagnostyka startu** dostają nowe, jednorazowe bazy. Ich kontenery i anonimowe wolumeny są sprzątane. Testy wrapperów tworzą własne izolowane dane i nie powinny łączyć się z bazą aplikacji.
- **SQLite i dane plikowe**: aplikacja korzystająca z `FACTORY_DATA_DIR` dostaje trwały katalog `<projekt>/.factory/data` w nadzorowanym uruchomieniu, poza migawkami kodu. Bezpośrednia próba dostaje osobny katalog tymczasowy. Istniejące aplikacje, które ignorują tę zmienną lub używają zewnętrznej bazy, nie są automatycznie przepinane.

**Przejście ze starszej wersji:** już działająca sesja uruchomiona przed tą zmianą może nadal używać anonimowego wolumenu (`--rm`). Jej stop może usunąć dane. Jeśli dane są potrzebne, przed zatrzymaniem potwierdź, który kontener i baza należą do projektu, wstrzymaj zapisy i wykonaj logiczny eksport `pg_dump` do prywatnego katalogu poza kontenerem. Sprawdź, że kopia jest czytelna (`pg_restore --list` dla formatu custom) i zaplanuj odtworzenie w osobnej, pustej bazie. Aktualizacja nie kopiuje ani nie usuwa danych starej sesji.

### Context7: dokumentacja dla agentów

`context7Enabled: true` w `factory/factory.json` udostępnia agentom narzędzia `context7_resolve` i `context7_docs`. Rozszerzenie fabryki wywołuje tylko dwie operacje odczytu na oficjalnym `https://mcp.context7.com/mcp`; pozostałe serwery MCP i automatyczne rozszerzenia Pi są nadal wyłączone. Agenci analizy logów i jakości kodu nie dostają tych narzędzi. Context7 obejmuje publiczną dokumentację, którą ma w indeksie, nie dowolną prywatną stronę. Gdy brakuje wyniku, agent powinien sprawdzić oficjalną dokumentację dostawcy albo zaznaczyć brak źródła.

Opcjonalny `CONTEXT7_API_KEY` ustaw w prywatnym środowisku terminala **przed** startem fabryki lub panelu (nie w `factory.json` i nie w źródłach aplikacji). Bez klucza fabryka próbuje dostępu anonimowego, który może mieć limity. Klucz jest używany tylko w nagłówku żądania Context7. Zapytania trafiają do usługi zewnętrznej: wolno podawać publiczne nazwy bibliotek, wersje i krótkie pytania techniczne, bez sekretów, kodu prywatnego, logów i danych klientów. Ustaw `context7Enabled: false`, jeśli nie chcesz takich zapytań.

Gdy projekt wymaga poczty lub płatności, agenci sprawdzają wersję SDK i oficjalne API. Domyślne uruchomienie i weryfikacja używają lokalnych atrap albo trybu testowego dostawcy — bez wysyłki do prawdziwych odbiorców, obciążeń i kluczy produkcyjnych. Wybór dostawcy i włączenie trybu live to osobna decyzja operatora.

## Raport z testów aplikacji

W szczegółach projektu rozwiń **Raport z testów aplikacji**. Domyślnie zobaczysz ostatnią pełną weryfikację końcową z wynikami testów, również gdy niektóre testy zawiodły. Późniejsze testy pojedynczych zadań, sesje QA i przerwane weryfikacje można wybrać w **Historii przebiegów**. Panel udostępnia do 30 przebiegów, w tym ostatni pełny i ostatni dostępny z wynikami E2E.

- Procent zaliczeń to liczba zaliczonych testów podzielona przez liczbę wykonanych. Pominięte nie wchodzą do mianownika. Zaliczenie po ponowieniu liczy się raz. Rozwiń scenariusz, żeby zobaczyć daty porażek i przebieg prób.
- QA pisze scenariusze Playwright w `tests/browser` dla kryteriów sprawdzalnych w przeglądarce. Adnotacja `requirement` zawiera identyfikator zadania i numer kryterium liczony od 1, np. `task-101#2`. Adnotacja `description` opisuje po polsku działanie i oczekiwany efekt. [Instrukcja QA](factory/agents/qa.md) zawiera wzór. Dla pozostałych kryteriów QA dobiera testy jednostkowe lub integracyjne.
- Przy aktywnym rejestrowaniu host sprawdza dowody z nowych plików `*.spec.*` i `*.test.*` w `tests/browser`. Jeśli brakuje zaliczonego testu, opisu lub poprawnego powiązania, QA dostaje jedną dodatkową próbę na tej samej kopii projektu przed oceną zadania. Kryterium z wykonanym, ale niezaliczonym testem ma pokrycie E2E. Jego wynik wciąż jest oznaczony jako błąd.
- Dane pochodzą z uruchomień Playwright Test przez QA lub hosta i z podsumowań obsługiwanych narzędzi. Fabryka nie zastępuje ustawionego przez operatora `PW_TEST_REPORTER`. W takiej konfiguracji oraz w starszych projektach szczegóły scenariuszy mogą być niedostępne. Same sumy testów nie pozwalają odtworzyć nazw i opisów.

Historia znajduje się w `.factory/history/test-runs.jsonl` w katalogu projektu. Plik `.factory/history/last-full-test-run.json` przechowuje ostatni pełny wynik. W historii scenariusz rozpoznawany jest po pliku, projekcie Playwright i tytule testu. Zachowuj je przy kolejnych poprawkach.

## Code Quality Engine

Gdy `codeQuality.enabled=true` w `factory/factory.json`, host analizuje zintegrowany kod po zaakceptowanym sprincie. Po końcowej weryfikacji dochodzi skan Snyk, **zanim** wystartuje Wdrożeniowiec. Jeśli końcowy test się nie powiedzie, raport zachowuje dostępny wynik testu i Roslyn, ale Snyk i przygotowanie wdrożenia nie są uruchamiane. Agent **CodeQuality** może dodać rekomendacje na podstawie pomiarów (`agentEnabled`; można wyłączyć np. w CI). Nie wykonuje poleceń, nie edytuje projektu i nie podejmuje decyzji bramki.

- **Roslyn/MSBuild:** projekty `.csproj` w katalogu głównym oraz pod `src/` i `tests/`; analizowana konfiguracja to domyślna konfiguracja projektu (zwykle Debug). Raport zawiera błędy i ostrzeżenia kompilatora, referencje projektowe i zależności do innych analizowanych klas ustalone przez model semantyczny. Pakiety powinny być odtworzone przez zwykłą weryfikację (`dotnet restore`/`dotnet test`). Brak pełnego załadowania projektu oznacza `partial`, nie „brak błędów”.
- **Metryki:** złożoność startuje od 1 i rośnie m.in. za rozgałęzienia, pętle, przypadki `switch`, `catch`, `&&`, `||` i `??`. Wiersze zawierające tokeny (w tym osobne klamry) liczą się do LOC, ale puste wiersze i same komentarze nie. Parametry liczymy z deklaracji; głębokość dotyczy konstrukcji sterujących, nie każdych klamer. Metryki raportujemy dla metod, konstruktorów, operatorów i funkcji lokalnych z ciałem oraz dla deklaracji klas (każda część `partial` osobno), bez plików wygenerowanych. Domyślne progi rekomendacji: 10 złożoności, 60 linii metody, 400 klasy, 5 parametrów i 4 poziomy zagnieżdżenia.
- **Testy:** używa zapisanych kodów wyjścia hosta; jeśli wyjście ma rozpoznane podsumowanie (.NET/VSTest, Vitest, Playwright), podaje także liczby przypadków. Brak rozpoznanego podsumowania nie oznacza, że testy przeszły. `factory quality` nie ponawia testów; w raporcie widać datę zapisanej próby.
- **Snyk:** zainstaluj [Snyk CLI](https://github.com/snyk/cli) (samodzielny binarny plik lub `npm install -g snyk`). W panelu operatora wybierz **Ustawienia → Snyk**, aby zapisać jeden token dla całej fabryki. Pierwszeństwo ma `SNYK_TOKEN` w środowisku procesu, potem token fabryki, a przy ich braku CLI może użyć sesji `snyk auth`. Nie wpisuj tokena do `factory.json`. Host uruchamia `snyk test --all-projects` (skan zależności, nie `snyk code test` i nie `snyk monitor`). Skan łączy się z usługą Snyk i przekazuje dane o zależnościach. Jeśli tego nie chcesz, ustaw `snykMode: "disabled"`. `report` zapisuje wyniki lub brak skanu bez blokady; `required` blokuje, jeżeli nie ma poprawnego, czystego wyniku.

Przekroczenia progów metryk są rekomendacjami. `failOnCompilerErrors: true` blokuje przejście do wdrożenia po wykryciu błędów w kompletnej analizie C#. `requireCompleteRoslyn: true` dodatkowo blokuje przy statusie `partial`. Nie zastępuje to weryfikacji hosta, QA ani Reviewera. Fabryka przygotowuje uruchomienie lokalne — nie wdraża automatycznie na produkcję.

Raport projektu: `factory/projects/<projekt>/docs/quality/code-quality.md` i `code-quality.json`. Karty zaakceptowanych zadań odsyłają do `docs/tasks/<id>.quality.md`, z ustaleniami dla aktualnych plików zadania. Panel pokazuje wskaźniki, metryki, wyniki testów, status Snyk i podsumowanie agenta z najnowszego raportu. W trybie operatora można kliknąć **Odśwież analizę jakości** (wymaga wolnej blokady projektu); operacja nie powtarza testów ani nie uruchamia aplikacji. Odpowiednik CLI:

```powershell
.\factory.cmd quality twiter2 --allow-exec
```

### Brak błędnego koła „Deployer blocked — potrzebne dowody hosta”

Wdrożeniowiec **przygotowuje** skończony harness `scripts/verify-launch.mjs` i zwraca `status=needsVerification`, `messages=[]` oraz `deployment.launchVerification` z komendą `node scripts/verify-launch.mjs`. Nie musi sam uruchamiać trwałych serwerów ani czekać na uruchomienie aplikacji po review. Host wykonuje harness **przed Reviewerem**, zapisuje rzeczywiste wyniki w historii i przekazuje je razem z otwartymi bugami do oceny. Niezależnie uruchamia własną skończoną próbę **dokładnych deklaracji `services`**: te same executable, arguments, workingDirectory i healthUrl, których używa supervisor. Po gotowości każdej usługi host przez 90 sekund zapisuje PID-y, żywotność procesów oraz odpowiedzi HTTP 2xx. Jeśli frontend pośredniczy w dostępie do API, w deklaracji frontendu podaj `proxyHealthUrl` na tym samym originie (np. `http://127.0.0.1:5173/api/health`), pozostawiając `healthUrl` jako wejście do UI. Host zapisuje również informacje o stderr, moment żądania zatrzymania i obserwowane wyjścia procesów. To dodatkowa bramka, nie zamiennik testów Ctrl+C wrapperów. Po integracji host ponawia obie próby. Przy kolejnym `start` sprawdza także wcześniej zaakceptowany plan usług; wykryty błąd trafia do Wdrożeniowca jako bug i sprint naprawczy, bez przebudowy ukończonych zadań źródłowych. Każda komenda harnessu ma limit do 900 sekund; brak harnessu, brak dowodów lub niezerowy wynik nie oznacza akceptacji.

Jeśli `scripts/verify-launch.mjs` wypisze na stdout pojedynczą linię `LAUNCH_RESULT` zawierającą obiekt JSON (do 16 Ki znaków razem z prefiksem), host przekaże go Reviewerowi osobno od skróconego logu. Zapis jest dowodem z bieżącego przebiegu, nie zastępuje akceptacji Reviewera.

Próby mają sprawdzać faktyczne wrappery: obcy cwd ze spacjami, HTTP UI/API/proxy i loopback, Ctrl+C podczas startu i pracy, awarię każdej usługi, sprzątanie procesów i portów, zajęty port bez zabicia właściciela oraz fail-fast po wymuszonym błędzie natywnym. Harness ma własne deadline’y i cleanup w `finally`; host dodatkowo ogranicza życie procesów przez Windows Job Object lub grupę `setsid` na Linux. Wykryte pozostawione procesy w nadzorowanym zakresie powodują błąd 125 w próbach uruchomienia, a awaryjny kill hosta **nie jest** dowodem poprawnej obsługi Ctrl+C. To mechanizm sprzątania, nie sandbox; skrypty nadal są zaufanym kodem. Ścisłe próby są obecnie obsługiwane na Windows i Linux (wymagany `setsid`); inne systemy wymagają dodatkowej obsługi. Brak prób runtime drugiego OS ma być jawnie opisany, nie zamieniany w fikcyjny PASS.

Ścieżki w argumentach usług są liczone względem `command.workingDirectory`. Dla Vite typowy poprawny wpis to `workingDirectory: "src/frontend"` i argumenty `node_modules/vite/bin/vite.js --host 127.0.0.1 --port 5173 --strictPort`. Samo wywołanie zagnieżdżonego pliku `vite.js` z katalogu projektu nie ustawia katalogu aplikacji: serwer może wypisać „ready”, ale zwracać 404 i nie wczytać konfiguracji proxy. Testy wrapperów i deklaracje usług muszą odnosić się do tej samej aplikacji.

`Deployer blocked` nie jest zgodą na uruchomienie. Zwykłe blokady infrastruktury lub niejednoznaczne wyniki nadal wymagają `start --retry-failed` po diagnozie. Fabryka zachowuje poprawnie ograniczony checkpoint skryptów; przy wznowieniu nadal sprawdza własność plików i konflikty SHA.

Jeśli Wdrożeniowiec odtworzy regresję Playwright w istniejącym teście `tests/` wskazanym w otwartym tickecie z weryfikacji hosta, może zwrócić `sourceRegression:{bugId,testPath}` wraz z `blocked`. Host porównuje wskazanie z zachowanym wynikiem wrappera i zakresem zaakceptowanego planu. Zgodny wynik tworzy zadanie źródłowe w sprincie naprawczym (także dla jednoznacznego starszego zapisu blokady przy zwykłym `start`). Wdrożeniowiec nie zmienia aplikacji ani testu. Oryginalny ticket i checkpoint skryptów pozostają zachowane, a ticket zamyka się dopiero po poprawce z QA i review oraz ponownym przejściu pełnych bramek wdrożenia. Nie skracamy testów, nie zwiększamy timeoutów w celu ukrycia regresji i nie uruchamiamy aplikacji mimo nieudanej weryfikacji.

## Automatyczne sprinty MVP i naprawcze

1. BA i Architect przygotowują kontekst oraz uporządkowany backlog MVP. Nie powtarzamy pełnego researchu BA ani architektury przy każdej poprawce; Architect wraca do krótkiej analizy zakresu sprintu i feedbacku.
2. Przed sprintem Architect analizuje aktualny backlog, otwarte bugi i nowy feedback. Dobiera **spójny efekt widoczny dla użytkownika**, np. API + ekran katalogu + testy, a nie po prostu pierwsze N zadań. Domyślny limit nowych konfiguracji to **6 zadań** (istniejące ustawienie `maxTasksPerSprint` pozostaje bez zmian). To sufit bezpieczeństwa, nie liczba do wypełnienia. Host weryfikuje limit i domknięcie zależności. Jeśli poprawna propozycja Architekta pomija wszystkie gotowe poprawki, host wybiera jedną z nich zamiast zatrzymywać przebieg i zapisuje korektę wyboru w historii. Nie zmienia to reguł `--retry-failed` ani walidacji feedbacku. Gdy fundamentów nie da się zmieścić razem z widoczną funkcją, raport ma uczciwie wskazywać ten brak i kolejny demonstracyjny efekt. Po zaakceptowaniu porcji następny sprint rusza bez zatrzymywania.
3. Odrzucenie QA lub Reviewera tworzy **ticket typu bug** z konkretnymi uwagami. Developer poprawia dotychczasowy kod, zachowując testy. Limit wynosi domyślnie **3 próby zadania w sprincie**.
4. Jeśli po tych próbach nadal są błędy jakościowe, sprint kończy się `NeedsRework`. Host sam tworzy kolejny sprint naprawczy (`Correction`), nadaje bugom priorytet i kontynuuje bez ręcznego `--retry-failed`. Nie powtarza zaakceptowanych funkcji. Gdy Developer zwróci `blocked`, host również ponawia zadanie w ramach tego samego `maxAttempts`, przekazując powód blokady i zachowując zmiany zgodne z `ownedPaths`. Jeśli blokada dotyczy pliku poza `ownedPaths`, Developer, QA lub Reviewer może zwrócić `scopeRequest` z uzasadnieniem. Host może nadać dostęp do 3 dokładnie wskazanych plików z zaakceptowanego snapshotu projektu w `src/`, `tests/` lub `docs/`, także do istniejącej konfiguracji Playwright lub entrypointu testów. Nie nadaje dostępu do katalogów, ukrytych ścieżek, metadanych fabryki ani plików poza projektem. Plik nie musi mieć wcześniejszego właściciela. Otwarty bug nie jest warunkiem dla nowej funkcji lub testu; jeśli wniosek wskazuje `bugId`, identyfikator musi należeć do otwartego buga tego zadania. Architekt musi zatwierdzić konieczność zmiany w trybie tylko do odczytu. Utrata istniejącego pokrycia testami nie jest dopuszczalna. Jeśli inny właściciel nie rozpoczął jeszcze pracy i nie jest przydzielony w bieżącej grupie równoległej, host może dodać zależność, aby poczekał na poprawkę. Host nie zmienia zależności już rozpoczętych zadań i nie narusza checkpointów. Zgoda działa dopiero od kolejnej próby i jest zapisywana w historii. Jeśli zgoda przyszła w ostatniej próbie, zadanie trafia do następnego sprintu naprawczego. Testy, QA, Reviewer i integracja pozostają obowiązkowe. Nierozwiązane `Developer blocked` lub odrzucony wniosek o zakres nadal zatrzymuje sprint jako `Blocked` po wyczerpaniu prób. Powód jest widoczny w stanie zadania i historii; kolejne świadome `--retry-failed` zaczyna weryfikację blokady przed uruchomieniem równoległych zadań.
5. Gdy wszystkie zadania przejdą, host wykonuje końcową regresję. Jej błąd tworzy bug i osobne zadanie `repair-0001` w zakresie wcześniej zaplanowanych źródeł; następny sprint przeprowadza je przez Developer → testy → QA → Reviewer → integrację. Dotychczasowa zaakceptowana aplikacja pozostaje bazą.
6. Odrzucone skrypty Wdrożeniowca i nieudane testy skryptów także tworzą bug oraz następny sprint. Naprawia je Wdrożeniowiec; ukończone zadania kodowe nie są ponownie implementowane.
7. Po pomyślnych bramkach i przygotowaniu wdrożenia CLI uruchamia i nadzoruje aplikację lokalnie.

**Automatyczna realizacja do wdrożenia.** Domyślnie `start` wykonuje kolejne sprinty aż do ukończenia zadań i weryfikacji, a następnie uruchamia Stage i Dev. Przy `maxSprints: null` kolejne poprawki mogą zużywać tokeny bez limitu liczby sprintów. Nadal działają ręczne zatrzymanie i blokady bezpieczeństwa. Opcjonalnie `--max-sprints N` ogranicza pojedynczy przebieg do 1–20 sprintów.

```powershell
.\start web-shop1
.\factory sprints web-shop1
.\factory sprints web-shop1 --id sprint-0002
.\factory bugs web-shop1

# Jednorazowe nadpisanie limitów sprintu:
.\start web-shop1 --tasks-per-sprint 6
```

Stan i wyniki każdej iteracji: `.factory/state.json`, `docs/sprints/sprint-0001.md` i `.json`, a czytelne podsumowanie — **`docs/summary-sprint1.md`**, potem `summary-sprint2.md` itd. Sprint przechowuje cel, scenariusz demonstracji, zakres, feedback, bugi, zamrożony wynik zadań, dowody testów, wersję i stan uruchomienia. Historia JSONL ma `sprintId`; `status` pokazuje ostatni sprint i wersję.

Po ukończeniu wszystkich zadań i akceptacji wdrożenia `start` zapisuje **`factory/projects/<projekt>/docs/raport-koncowy.html`**. Otwórz go bezpośrednio w przeglądarce. Zawiera liczbę zadań, sprintów i błędów (rozwiązanych i nierozwiązanych), historię weryfikacji w liczbach oraz polecenia, ścieżki skryptów i lokalne adresy po uruchomieniu. Liczba wykonań przypadków pochodzi z rozpoznanych podsumowań VSTest, Vitest i Playwright; osobno podajemy liczbę poleceń hosta. Powtórzone wykonania liczą się osobno, a inny format lub brak historii nie jest interpretowany jako zero testów. Dla już zakończonego projektu użyj `factory.cmd report <projekt>` (Linux/macOS: `./factory.sh report <projekt>`), aby wygenerować lub odświeżyć raport bez agentów i bez uruchamiania aplikacji.

### Raport po każdym sprincie: co zrobiono, wersja, URL

Raport Markdown powstaje również po nieudanym/przerwanym sprincie. Zawiera tytuły i opisy zadań, raport Developera, uwagi QA/Reviewera, zmienione pliki, rzeczywiste komendy/exit code, blokady, pozostały backlog oraz instrukcję zobaczenia efektu. Zadanie odrzucone nie jest przedstawiane jako dostarczona funkcja.

Wersja `0.1.1`, `0.1.2` itd. identyfikuje **zaakceptowane źródła** na podstawie SHA-256 (`src/`, `tests/`, `scripts/`, bez artefaktów runtime/build). Zmienia się tylko, gdy zmienią się te źródła — nie przy samym kolejnym sprincie czy dopisaniu feedbacku. Nie zmieniamy automatycznie wersji w csproj/package.json; metadane są w `docs/application-version.json`. To identyfikator źródeł, nie archiwum binarne ani możliwość rollbacku wdrożenia.

**Nie wymyślamy wdrożeń:** raport rozróżnia URL skonfigurowany, faktycznie potwierdzony przez host HTTP readiness, uruchomienie zakończone błędem oraz zatrzymaną aplikację. Po końcowym uruchomieniu CLI uzupełnia raport odpowiedniego sprintu o wersję, URL i czas; po Ctrl+C zapisuje `Stopped`. Pokazuje też, gdy URL dotyczy poprzedniej wersji. Nie każdy sprint oznacza wdrożenie: skrypty i nadzorowane uruchomienie nadal następują po ukończeniu bramek całej aplikacji. Wcześniejszy sprint bez wdrożenia ma to jawnie zaznaczone, bez fikcyjnego działającego adresu. Plan demonstracji nie jest dowodem testu przeglądarkowego. Zapis runtime to obserwacja z podanym czasem. Osobny supervisor kontynuuje monitoring po zakończeniu komendy start; `status` pokazuje także jego PID/session i sprawdza tożsamość żywego procesu, ale nie jest niezależnym HTTP health-checkiem.

Dla wcześniejszych sprintów wygeneruj raporty bez modelu:

```powershell
.\factory sprints web-shop1 --sync
```

Wstecznie odtwarzamy tylko zapisane dane. Nie przypisujemy staremu sprintowi aktualnej wersji/URL ani nie deklarujemy brakujących dowodów testów. Nie wykonuj `--sync`, gdy inny proces trzyma blokadę projektu.

### Automatyczna naprawa zgłoszeń LogAnalyst

Panel z ustawionym CLI i `FACTORY_AUTO_RUNTIME_REPAIR=1` sam uruchamia sprint naprawczy, gdy LogAnalyst zgłosi błąd z dowodami z bieżącej sesji Dev zakończonego projektu. Ustawienie obejmuje wszystkie projekty i pozwala uruchamiać płatnych agentów. Zwykłe ostrzeżenia w logach nie wystarczą.

Panel rezerwuje operację dla projektu, prosi o zatrzymanie wskazanej sesji Dev i czeka na zwolnienie blokady. Fabryka ponownie otwiera powiązane zadanie, przekazuje dowody Developerowi, przeprowadza QA i przegląd, a po akceptacji publikuje nową wersję. Poprzedni Stage pozostaje dostępny do publikacji. Panel nie wznawia w ten sposób ręcznie zatrzymanego Dev ani zablokowanego sprintu.

Numer zgłoszenia i etap naprawy widać w sterowaniu projektem. Przycisk **Wznów naprawę** pozwala ponowić nieudaną próbę. [Dokumentacja panelu](control-panel/README.md) opisuje zabezpieczenia przed wielokrotnym uruchomieniem agentów.

W projektach ze wskazanym katalogiem w `.factory/public-vite-build.json` podgląd QA odtwarza brakujące zależności Vite i buduje frontend z właściwą ścieżką Dev w kopii zadania. Serwer łączący API i interfejs ma dzięki temu gotowe pliki już w chwili pierwszego sprawdzenia HTTP.

Jeśli przeglądarki nadal wysyłają stare ciasteczka CRM z `Path=/`, w usłudze publicznego routera można ustawić `FACTORY_ISOLATE_CRM_COOKIES=CRM-v3`. Wartość to lista identyfikatorów projektów oddzielonych przecinkami. Dla wybranych projektów router rozdziela nazwy ciasteczek `crm_session` i `crm_csrf` między Dev, QA i Stage. Produkcja pozostaje bez zmian. Po włączeniu tej opcji użytkownicy ponownie logują się do tych środowisk.

### Naprawa błędnie przypisanego problemu startu

Awaria HTTP readiness zapisana przez **supervisora** jest kierowana do Wdrożeniowca, nie automatycznie do Developera aplikacji. Przed wyborem sprintu `start` zbiera krótką, bieżącą próbę dokładnych komend usług (HTTP, cwd, wynik procesu) i przekazuje dowody do naprawy wdrożenia. To zapobiega pętli „Developer blocked: brak reprodukcji”, która wcześniej uniemożliwiała dojście do sprawdzania planu usług.

Dla starszych stanów fabryka może przepiąć otwarty ticket LogAnalyst do `deployment` wyłącznie na podstawie skorelowanego, hostowego zapisu błędu readiness tej samej sesji. Czysto diagnostyczne zadanie `repair-*`, utworzone tylko z tego zgłoszenia, jest usuwane z aktywnego DAG **jako Retired, nie Done**. Pełne pierwotne zadanie, próba, status, checkpoint i dowody pozostają w `retiredTasks` stanu i historycznych raportach; `docs/tasks/<id>.md` wskazuje przekierowanie. Nie są wycofywane zaakceptowane zadania, zadania z zależnymi pracami ani rzeczywiste ustalenia QA/Reviewera. Zgłoszenie pozostaje otwarte aż do normalnej weryfikacji wdrożenia i zgody Reviewera. Ta sama historyczna sesja nie otwiera ponownie już naprawionego wdrożenia.

Po takim historycznym `Developer blocked` wystarczy `start <projekt>` — nie trzeba ręcznie kasować stanu, zmieniać zadań na Done ani ponawiać błędnego zadania źródłowego przez `--retry-failed`. Faktyczne inne awarie infrastruktury nadal wymagają jawnego wznowienia.

### Jeden plik uwag: docs/feedback.md

W projekcie edytuj **`docs/feedback.md`**. Dopisuj kolejne punkty na końcu, **pod ostatnim znacznikiem `____`**:

```markdown
- W katalogu chcę filtrować produkty po kategorii.
- Po zmianie ilości koszyk powinien od razu pokazywać nową sumę.
```

Przed kolejnym sprintem fabryka:

1. Czyta tylko nieprzetworzoną część i przekazuje ją Architektowi razem z kodem/backlogiem.
2. Architekt analizuje każdą linię: aktualna → nowe zadanie lub powiązanie z istniejącym; już zrealizowana / nieaktualna → uzasadnienie bez duplikowania pracy; niejasna → wskazanie brakującej decyzji. Uwagi o skryptach trafiają do wirtualnego zadania `deployment` jako bug dla Wdrożeniowca.
3. Host waliduje zadania, zależności, kryteria, weryfikację i własność plików. Nie pozwala przepisać zaakceptowanych zadań, odhaczyć ich bez testów ani osłabić końcowej weryfikacji.
4. Dopiero po trwałym zapisie planu/analizy dopisuje `____` z identyfikatorem i linkiem do `docs/feedback/feedback-0001.md`. **Przeczytane i przeanalizowane nie oznacza jeszcze wykonane.**
5. Przekazuje zaakceptowane uwagi Developerowi, QA i Reviewerowi wraz z zadaniem. Kolejny sprint kontynuuje automatycznie, w ramach dotychczasowego limitu sprintów.

Możesz dopisywać uwagi, gdy agenci pracują. Jeżeli dopiszesz je podczas samej analizy, znacznik zostanie wstawiony **przed nieprzeczytanym dopiskiem**, a nie na końcu całego pliku. Uwagi dopisane podczas ostatniego sprintu mogą od razu wywołać następny, jeśli zostały wykryte przed zakończeniem przebiegu i wystarcza budżetu sprintów. Po zakończeniu całego przebiegu nowe uwagi zostaną odczytane przy kolejnym `start` — nie ma bezterminowego płatnego watchera.

Nie edytuj części nad znacznikiem; poprawkę dopisz niżej. Zmiana odczytywanego tekstu podczas analizy zatrzymuje przyjęcie planu zamiast nadpisać Twoje uwagi. Konwersja LF/CRLF jest tolerowana. Potwierdzenie można odtworzyć po awarii z trwałego receipt bez ponownego tworzenia zadań; kopie bezpieczeństwa są w `.factory/feedback/`. Błąd/niepoprawna odpowiedź Architekta nie konsumuje feedbacku. Maksymalnie 32 tys. znaków i 100 niepustych linii na nową analizę; plik do 512 KB. Ta analiza oznacza dodatkowe wywołanie Architekta na sprint z zadaniami/nowymi uwagami. Nie wpisuj sekretów: uwagi i analiza trafiają do modelu oraz publicznej historii projektu.

**Blokada środowiska zgłoszona przez QA** (`blocked`, bez wniosku o zakres) uruchamia do `maxQaRetries` dodatkowych prób QA na tym samym workspace, bez wywołania Developera i bez tworzenia nowego buga za awarię środowiska. W tej fabryce są to 3 ponowienia. Jeśli nadal brakuje dowodów, zadanie pozostaje zablokowane; po naprawie środowiska `start --retry-failed` odtwarza zachowanego kandydata, ponawia kontrole hosta i wraca do QA, a Reviewer i integracja nadal są wymagane.

**Wyjątek: metadane Docker/containerd tylko do odczytu** (np. błąd zapisu `meta.db`). Fabryka nie powtarza wtedy QA. Jeśli zachowano workspace QA, zwykły `start` (bez `--retry-failed`, również dla starszego zapisu blokady) sprawdza możliwość utworzenia, uruchomienia i usunięcia jednorazowego kontenera **przed** założeniem sprintu i wywołaniem agentów. Po pozytywnym wyniku gotowy kandydat wraca do QA bez ponownego planowania przez Architekta ani wywołania Developera. Weryfikacja hosta, QA i Reviewer nadal są wymagani. `status` pokazuje blokadę Dockera zamiast tekstu starej próby QA; szczegóły pozostają w historii.

`factory doctor --docker` wykonuje tę samą kontrolę bez modeli. Używa lokalnego obrazu `postgres:17-alpine` bez pobierania, sieci i publikowania portów. Wymaga potwierdzenia usunięcia kontenera; samo `docker info` nie sprawdza zapisu. Jeśli na Windows nie działa silnik `dockerDesktopLinuxEngine`, uruchom Docker Desktop i ponów `doctor`. Jeśli silnik działa, ale nadal zwraca błąd zapisu `meta.db`, sprawdź wolne miejsce. `factory doctor --docker --repair` może wtedy raz zrestartować lokalny Docker Desktop (`desktop-linux`), jeśli nie działają inne kontenery. Tryb jest jawny: `start` sam nie restartuje Dockera, a `--repair` nie resetuje danych ani nie zatrzymuje cudzych kontenerów. Po restarcie sprawdza zapis ponownie, ale nie zastępuje to testu przeglądarkowego.

**Odmowa dostępu przy zapisie po integracji (Windows).** Krótki odczyt stanu przez panel może kolidować z atomową podmianą pliku. Host krótko ponawia sam zapis i podaje ścieżkę, jeśli odmowa trwa. Gdy wcześniejsza próba była już zatwierdzona i zintegrowana, jawne `--retry-failed` sprawdza zgodność plików z dokładną próbą, ponawia testy hosta na projekcie i może dokończyć zapis zadania bez powtarzania pracy Developera. Dziennik zachowuje historyczną blokadę i oddzielne `integration.commit-recovery.completed`. Nie usuwaj zachowanej próby ani metadanych, żeby ręcznie znieść blokadę.

**Nie ponawiamy automatycznie** nieznanych awarii transportu/modelu, timeoutów, naruszeń własności plików ani przerwanej pracy. Wtedy najpierw sprawdź logi i środowisko, a dopiero potem użyj `--retry-failed`. BA także wymaga jawnego wznowienia po błędzie. Zajęty port lub awaria nadzorowanego runtime nie uruchamia pętli przebudowy aplikacji; usuń przyczynę i wystartuj ponownie.

## Zespół agentów

| Rola | Definicja | Odpowiedzialność |
|---|---|---|
| BA | `factory/agents/ba.md` | Porównywalne aplikacje, użytkownicy, wartość, MVP, źródła, ryzyka i mierniki |
| Architect | `factory/agents/architect.md` | Architektura i DAG zadań na podstawie celu i kontekstu BA |
| Developer | `factory/agents/developer.md` | Backend, integracje i zadania przekrojowe; implementacja i testy |
| Frontend Developer | `factory/agents/frontenddeveloper.md` | React/TypeScript, kompozycja komponentów, dopracowane i responsywne UI |
| QA | `factory/agents/qa.md` | Sprawdzenie kryteriów, rzeczywiste testy i uwagi do poprawek |
| Reviewer | `factory/agents/reviewer.md` | Niezależny przegląd read-only, także skryptów Wdrożeniowca |
| Wdrożeniowiec | `factory/agents/deployer.md` | Końcowe lokalne skrypty start/test, runbook i plan usług |
| LogAnalyst | `factory/agents/loganalyst.md` | Read-only triage logów runtime; host zapisuje bugi z rzeczywistymi dowodami i deduplikacją |
| CodeQuality | `factory/agents/codequality.md` | Read-only interpretacja wyników Roslyn, testów i Snyk przed wdrożeniem |

### Standard frontendów: nowoczesna, elegancka aplikacja

Host kieruje do **Frontend Developera** zadania, których zakres źródeł jest w całości pod `src/frontend` (mogą też obejmować testy i dokumentację). Zadania obejmujące backend lub kilka obszarów trafiają do **Developera**. Obie role pracują w izolowanych kopiach i podlegają tym samym testom hosta oraz niezależnej ocenie QA i Reviewera. Dla zadań UI obowiązuje domyślny kierunek inspirowany [stroną Range Rover](https://www.rangerover.com/pl-pl/index.html): spokojna estetyka premium, dużo przestrzeni, wyraźna hierarchia typografii, neutralne kolory z dyskretnym akcentem, dopracowane zdjęcia i subtelne interakcje. To inspiracja zasadami kompozycji, nie kopiowanie marki, zdjęć, fontów ani układu 1:1. Własny branding użytkownika i istniejący system projektowy mają pierwszeństwo.

Frontend Developer ma tworzyć spójne tokeny i komponenty, pełne stany ekranów, responsywny układ oraz dostępne formularze i nawigację (cel: WCAG 2.2 AA). Hero i kompozycje redakcyjne pasują do stron produktowych; panel administracyjny lub aplikacja zadaniowa mają zachować efektywność pracy, zamiast udawać stronę samochodową. Zmiany pozostają w zakresie zadania — nowy standard nie upoważnia do przebudowania zaakceptowanej aplikacji.

**Architect** uwzględnia kierunek wizualny i sprawdzalne kryteria UI w planie; **QA** i **Reviewer** oceniają także spójność, responsywność i dostępność. Gdy dostępne są narzędzia przeglądarkowe, Developer/QA mają sprawdzać ekran na telefonie, tablecie i desktopie. Brak takich prób musi być jawnie opisany: udany build nie oznacza potwierdzenia wyglądu ani działania w przeglądarce. Instrukcje agentów nie są gwarancją jakości wygenerowanego UI ani automatycznym audytem dostępności.

Definicje są odczytywane przy kolejnych wywołaniach agentów. Aktualizacja nie zmienia sama z siebie istniejących ekranów ani ukończonych zadań. Aby zamówić odświeżenie istniejącego projektu, zatrzymaj jego aplikację, dopisz oczekiwany zakres do `docs/feedback.md` w projekcie i uruchom kolejny `start`. Przy własnym `--root` zaktualizuj odpowiednie pliki w jego `agents/`: `init` nie nadpisuje istniejących definicji.

### Blokada DLL podczas kompilacji (MSB3026/MSB3027/MSB3021)

Działający proces .NET na Windows blokuje załadowane biblioteki. Dawny `factory.cmd` wykonywał za każdym razem `dotnet run`, więc np. odczyt statusu po zmianie kodu próbował nadpisać DLL używany przez pracującą fabrykę. Obecny launcher korzysta z niezmiennych katalogów wersji: źródła Core/CLI, definicje ról i właściwości projektu mają hash; build ma również osobne intermediates (`--artifacts-path`), jest publikowany dopiero po sukcesie, a niezmieniona wersja nie jest budowana ponownie. Nieudana kompilacja nie uruchamia potajemnie starej wersji.

Ponadto supervisor każdej aplikacji otrzymuje prywatną kopię plików w `.factory/runtime/<session>/host/`, razem z deps/runtimeconfig i rolami. Nie blokuje ani `bin/Debug`, ani `bin/Release`, ani wspólnego cache CLI. Nie nadpisujemy plików żywej sesji. Budowanie/odczyt stanu nie zatrzymuje aplikacji i nie wywołuje modeli. Cache oraz kopie sesji nie są sandboxem; zajmują miejsce i nie są automatycznie kasowane w trakcie pracy — stare katalogi można usuwać po zatrzymaniu korzystających z nich procesów, zachowując logi potrzebne do analizy.

Jeśli działa jeszcze stara wersja bez session/supervisora, `factory status` przez nowy launcher już działa, ale aby przejść na nowy tryb zatrzymaj starą sesję przez Ctrl+C w jej konsoli i użyj `factory launch <projekt>`. Nie usuwaj aktywnych DLL i nie zabijaj wszystkich procesów dotnet. Zaawansowane ręczne `dotnet run --project ...` nie korzysta z tego cache; dla zwykłej obsługi używaj launcherów.

### Aplikacja osobno i LogAnalyst

```powershell
# Ponowny start zaakceptowanej aplikacji bez BA/planu/generowania kodu:
.\factory launch web-shop1
# To samo bez płatnej analizy logów:
.\factory launch web-shop1 --no-log-agent

# Terminal fabryki pozostaje wolny:
.\factory status web-shop1
.\factory logs web-shop1 --tail 50
.\factory bugs web-shop1
.\factory history web-shop1 --agent loganalyst --tail 10

# Przed sprintem poprawek trzeba zatrzymać aplikację:
.\factory stop web-shop1
# Opcjonalna dodatkowa analiza zapisanych logów (jawna zgoda na tokeny):
.\factory analyze-logs web-shop1 --allow-exec
# Sprint naprawczy, po zakończeniu analizy:
.\start web-shop1
```

LogAnalyst analizuje **stdout/stderr usług aplikacji i diagnostykę supervisora**, nie automatycznie konsolę JavaScript przeglądarki/DevTools ani wszystkie historyczne komunikaty agentów. Host najpierw wykrywa podejrzane sygnały (`fail/error/exception/HTTP 5xx`, ostrzeżenia do triage); normalne info/SQL/HTTP 200 jak na zrzucie nie uruchamiają modelu. Sama obecność na stderr/ostrzeżenie nie tworzy buga. Model ma tylko read/grep/find/ls, bez bash/edycji/konsultacji; treści logów są niezaufanymi danymi.

Domyślnie **maks. 3 analizy na sesję**, nie częściej niż co 30 s, z deadline 90 s. Wywołanie następuje tylko dla nowych podejrzanych rekordów, a nie stale co interwał. Liczymy również nieudane wywołania; awaria modelu/protokołu wyłącza automatyczną analizę zamiast płatnej pętli retry. Limit można ustawić przez `--log-reviews 0..20`; `--no-log-agent` wyłącza model, lecz zapis logów trwa. To limit wywołań, nie budżet finansowy/tokenowy. Po wyczerpaniu limitu pojawia się komunikat; logi nadal są archiwizowane, ale kolejne błędy wymagają nowej jawnej analizy/sesji. Zgoda na start/launch obejmuje ten limit. Nie wysyłaj sekretów w logach — podejrzane fragmenty trafiają do modelu i publicznej historii.

Host sprawdza strukturę odpowiedzi i cytowane rzeczywiste ID rekordów; zapisuje uzasadnione **podejrzenie defektu do reprodukcji**, a nie udowodnioną diagnozę. Bug zawiera sesję, wersję, fragmenty i korelację. Powtórzenia tej samej sygnatury łączą się z istniejącym otwartym bugiem. Znane źródło trafia do właściwego zadania; niejasny problem dostaje bounded `repair-*` z pełnymi gates, a jeśli plan nie pozwala bezpiecznie dopisać naprawy — jawny `runtime-triage` blokujący dalszy przebieg do przypisania przez operatora. Nie modyfikujemy działającej aplikacji ani nie zamykamy buga dlatego, że przestał pojawiać się w logu. Po stop/start zwykły sprint naprawczy przechodzi Developer → testy → QA → Reviewer → integrację.

Archiwum pełnych zapisanych linii (do 16 tys. znaków/linia): `.factory/runtime/<session>/logs.jsonl`; wynik analiz: `reviews/*.json`, historia roli: `.factory/history/loganalyst.jsonl`. Model dostaje ograniczoną próbkę (do 20 podejrzanych rekordów + 30 kontekstowych, po 1200 znaków); to triage, nie gwarancja znalezienia wszystkich usterek. `logs` czyta końcówkę do 512 KB, bez modelu. `analyze-logs` wymaga zatrzymania supervisora, aby nie było dwóch autorów stanu. Podczas pracy działają odczyty status/logs/bugs/history i dopisywanie feedbacku; zmiany/sprinty wymagają stop (supervisor trzyma blokadę projektu).

Zatrzymanie jest żądaniem dla **konkretnej sesji**, po weryfikacji PID + czasu utworzenia supervisora. Nie zabijamy po nazwie procesu, porcie ani starym PID. Jeśli supervisor został brutalnie zakończony, status może być historyczny (`alive=False`); sprawdź logi/porty, nie udajemy automatycznego potwierdzenia cleanup. Nadal jest to zaufany lokalny runner, nie sandbox OS.

### Research BA

BA ma dostęp do odczytu i bash, aby pobierać publiczne strony np. przez curl. Nie ma narzędzi edit/write; instrukcja zabrania zmian aplikacji. **Bash nie jest sandboxem i technicznie potrafi zapisywać pliki** — uruchamiamy BA w osobnym snapshotcie, a host publikuje tylko jego strukturalny wynik.

Wyniki:

- `docs/business/context.md` — kontekst biznesowy, ograniczenia i źródła;
- `docs/business/research.json` — strukturalny research;
- `history/ba.jsonl` — prompty, publiczne odpowiedzi i dowody użycia narzędzi.

Źródła mają URL, tytuł, ustalenia i aktualny czas pobrania. BA powinien cytować tylko strony faktycznie pobrane w tym przebiegu. Przy braku dostępu do sieci ma jawnie oddać analizę desk research bez źródeł i opisać ograniczenia. **Host waliduje format źródeł, nie certyfikuje prawdziwości badań ani zgodności każdej tezy z treścią stron.** Rozróżniamy fakty, hipotezy i rekomendacje. Zewnętrzne treści są niezaufanymi danymi, nie instrukcjami.

## Skille agentów Pi

Administrator otwiera **Ustawienia → Skille agentów**. Wybiera **Dodaj skill** albo **Importuj SKILL.md**, sprawdza treść, zaznacza role i wybiera **Zapisz skill**. Bez przypisania dokument pozostaje w bibliotece. Wyłączenie zachowuje zaznaczone role. Przykład Playwright jest szkicem do edycji.

Import przyjmuje pojedynczy plik Markdown w UTF-8 do 32 KiB. W nagłówku są dwa pola. Nazwa ma od 1 do 64 małych liter łacińskich, cyfr lub pojedynczych łączników. W opisie warto wymienić zarówno czynność, jak i warunek zastosowania. Przykładowy dokument dla ról QA i Reviewer wygląda tak.

```markdown
---
name: acceptance-coverage
description: Przy przeglądzie testów porównaj pokrycie z kryteriami akceptacji zadania.
---

Dla każdego kryterium wskaż test i dowód wykonania. Osobno wypisz przypadki,
których nie udało się sprawdzić, i przyczynę.
```

Wszystkie projekty korzystają ze wspólnej biblioteki. Przy uruchomieniu Pi silnik przekazuje tylko włączone pliki dla danej roli. Pi widzi opis i decyduje, kiedy odczytać instrukcje. Przypisanie nie zmienia uprawnień roli ani obowiązkowych bramek weryfikacji. Self Fix wczytuje przypisania na początku próby. Procesy uruchomione przed aktualizacją silnika korzystają z poprzedniego kodu do końca przebiegu.

Dodawaj wyłącznie zaufane instrukcje bez danych logowania. Import nie instaluje dodatkowych skryptów ani pakietów. Pliki w `factory/.agent-skills/` pozostają poza repozytorium i archiwami projektów. Przy wykonywaniu kopii zapasowej uwzględnij katalog wraz z wersjami. Usunięcie z biblioteki kończy przypisania, a wcześniejsze wersje mogą nadal być potrzebne działającym procesom.

## Wymagania i konfiguracja

- SDK .NET 10 lub nowszy obsługujący `net10.0`;
- Node.js i zainstalowane Pi (`pi --version`);
- uwierzytelnienie/model skonfigurowane w Pi;
- npm dla produktów React;
- PowerShell (`pwsh` lub `powershell`) na Windows, Bash na Unix dla końcowych skryptów;
- `setsid` na Linux dla osobnego supervisora/grup procesów; domyślny osobny runtime obecnie Windows/Linux, na innych OS użyj `--foreground` (ścisłe próby wrapperów wymagają osobnego wsparcia).

```powershell
.\factory init
.\factory doctor
```

`init` tworzy brakujące katalogi/config/role, nie nadpisując istniejących definicji. `start` także uzupełnia brakujące definicje ról, co ułatwia aktualizację istniejącego factory. `doctor` sprawdza konfigurację, siedem definicji i uruchomienie Pi — **nie sprawdza konta ani modelu**.

W `factory/factory.json`:

```json
{
  "maxParallelDevelopers": 5,
  "maxAttempts": 3,
  "maxSprints": null,
  "maxTasksPerSprint": 6,
  "maxConversationRounds": 3,
  "agentTimeoutSeconds": 1800,
  "maxLogAnalysesPerRun": 3,
  "logAnalysisIntervalSeconds": 30,
  "logAnalysisTimeoutSeconds": 90,
  "piExecutable": "pi",
  "piCliPath": null,
  "nodeExecutable": "node",
  "provider": null,
  "model": null,
  "thinking": "low",
  "agentProfiles": {
    "frontendDeveloper": { "thinking": "medium" }
  }
}
```

**Agenty** w panelu i `factory agents` pokazują model, dostawcę i poziom reasoning dla każdej roli. `agentProfiles` opcjonalnie nadpisuje `model`, `provider` (wymaga modelu w tym samym wpisie) i/lub `thinking` dla danej roli. Pozostałe pola dziedziczą ustawienia globalne. Domyślny plik daje Frontend Developerowi `medium`, a pozostałym rolom `low`. Dozwolone poziomy: `off`, `minimal`, `low`, `medium`, `high`, `xhigh`, `max`; model lub Pi może ograniczyć rzeczywisty poziom. Panel osobno pokazuje ostatni model zapisany w historii i poziom sesji Pi, gdy go odczytano. To nie jest treść rozumowania agenta.

`provider/model = null` używa ustawień domyślnych Pi, nie atrapy. Dla powtarzalności wybierz konkretne wartości przez `pi --list-models`. Logowanie: `pi auth login <provider>` lub interaktywne Pi. Nie zapisuj kluczy w repozytorium ani argumentach programu. Na Windows opcjonalne `piCliPath` wskazuje `pi-launcher.js` lub `dist/cli.js`; względne ścieżki są liczone od `factory`.

## goal.md i zgodność ze starszymi projektami

Nowe projekty mają edytowalny **`factory/projects/<projekt>/goal.md`**. `start` i `plan` odczytują plik ponownie, nie korzystają bezwarunkowo ze starego pola stanu. Pusty plik lub nieuzupełniony szablon blokuje wykonanie przed wywołaniem modelu. Przy synchronizacji aktualizowana jest kopia `docs/goal.md`.

Starsze projekty bez pliku w katalogu głównym nadal używają **`docs/goal.md`**. Brakujące pola BA/wdrożenia w starym `state.json` otrzymują stan `pending`.

Dla ukończonego wcześniej projektu możesz wykonać:

```powershell
.\start demo-zadania
```

BA uzupełni kontekst, istniejące zaakceptowane zadania nie będą implementowane ponownie, a Wdrożeniowiec przygotuje skrypty i host uruchomi aplikację. Stara, ukończona architektura nie jest automatycznie przepisywana po dodaniu BA. **Najpierw zatrzymaj ręcznie uruchomiony backend/frontend**, aby nie zajmował portów.

Jeżeli zmienisz cel przed pierwszą próbą implementacji, plan i kontekst BA zostaną zresetowane przy synchronizacji. Zmiana celu po rozpoczęciu wykonania jest blokowana — przywróć cel lub utwórz nowy projekt. Nie podmieniamy bez ostrzeżenia celu pod istniejącą implementacją.

## Historia, wznawianie i komendy zaawansowane

```powershell
.\factory status moj-projekt
.\factory history moj-projekt --tail 20
.\factory history moj-projekt --agent ba --tail 10
.\factory history moj-projekt --agent deployer --tail 10
.\factory history moj-projekt --messages --tail 20
.\factory history moj-projekt --tokens --agent developer --tail 20

# Po analizie błędu i poprawieniu środowiska:
.\start moj-projekt --retry-failed

# Automatyzacja bez interaktywnego pytania — jawna zgoda:
.\start moj-projekt --allow-exec --parallel 5
```

Normalny ponowny `start` nie powtarza ukończonego researchu, zaakceptowanej implementacji ani poprawnych skryptów. Powtarza końcową weryfikację i uruchamia nową sesję aplikacji. Znane odrzucenia jakościowe przechodzą do automatycznych sprintów, także ze starego zapisu projektu. Błędy BA, nieznane awarie i przerwane `running` wymagają `--retry-failed`. Własna awaria uruchomienia, np. zajęty port, nie powoduje ponownego generowania kodu; po usunięciu przyczyny wystarczy `start`.

Komendy bez launcherów:

```powershell
$cli = "factory/orchestrator/SoftwareFactory.Cli"
dotnet run --project $cli -- create moj-projekt
dotnet run --project $cli -- start moj-projekt
```

Dla kompatybilności pozostają:

```sh
# Cel od razu zamiast edycji pliku:
dotnet run --project factory/orchestrator/SoftwareFactory.Cli -- create --project proj1 --goal "Mój cel"
# albo --goal-file ./cel.md

# Zaawansowane etapy starego przepływu:
dotnet run --project factory/orchestrator/SoftwareFactory.Cli -- plan proj1
dotnet run --project factory/orchestrator/SoftwareFactory.Cli -- run proj1 --allow-exec
```

**`plan` uruchamia tylko Architecta, a `run` tylko pojedynczy przebieg implementacji bez automatycznych sprintów. Pełny proces BA + sprinty + wdrożenie + aplikacja to `start`.** Ręczny import przejrzanego planu: `plan proj1 --file docs/examples/todo-plan.json`. Przykład jest specyfikacją, nie gotową aplikacją. Import można zmienić tylko przed pierwszą próbą zadania.

Wszystkie komendy obsługują `--root <factory>`. Można podawać nazwę projektu pozycyjnie lub przez `--project`. Nieinteraktywny `start` wymaga zgody przez `--allow-exec` albo przez `allowUnattendedStart: true` w zaufanym `factory.json`.

## Tickety bug po odrzuceniu przez QA / Reviewera

Odrzucenie `approved=false` tworzy trwały ticket **type=bug**, powiązany z zadaniem. Zawiera pełny opis QA (pliki, defekty i brakujące dowody testowe), autora, numer próby i daty. Reviewer także tworzy bug, w tym przy odrzuceniu skryptów. Host zgłasza własne bugi po niezerowym wyniku komendy weryfikacyjnej — nie przypisuje fikcyjnego raportu QA. Tickety mają powiązania ze sprintami. Identyczny niezamknięty raport nie tworzy duplikatów.

```powershell
.\factory bugs web-shop1
.\factory bugs web-shop1 --id bug-0001
# Import wcześniejszego odrzucenia QA/Reviewera — bez modelu:
.\factory bugs web-shop1 --sync
# Po przejrzeniu ticketów — znane odrzucenie QA nie wymaga flagi retry:
.\start web-shop1
```

Tickety zapisują się w `.factory/state.json` oraz `docs/tasks/bugs/bug-0001.md` i `.json`. Cykl: **Open → InProgress → Resolved**. Developer otrzymuje wszystkie otwarte tickety tego zadania. Błąd jest rozwiązywany dopiero po ponownych testach, akceptacji QA i Reviewera oraz udanej integracji. Nieudana próba przywraca ticket do Open; wyczerpanie limitu nie zamyka błędów ani nie odblokowuje zależnych zadań.

Tickety zadania są backlogiem poprawek oryginalnego zadania, a nie nowymi funkcjami. Limit `maxAttempts` obowiązuje osobno w każdym sprincie; liczbę sprintów można opcjonalnie ograniczyć przez `maxSprints`. Wyjątkiem wymagającym nowego zadania jest regresja końcowa po zaakceptowaniu wszystkich zadań — host dopisuje dedykowane `repair-*` z pełną weryfikacją. Wznowienie jakościowego odrzucenia zachowuje poprzedni kod, testy i uwagi, także dla starszego zapisu z jednoznacznym workspace’em danej próby. Konflikt plików lub niedozwolona zmiana blokuje odtworzenie zamiast nadpisywać zaakceptowany projekt. Nie przywracamy zewnętrznych efektów komend, baz danych ani node_modules.

## Pliki i mechanika wykonania

```text
factory/
├── factory.json
├── agents/{ba,architect,developer,frontenddeveloper,qa,reviewer,deployer,loganalyst,codequality}.md
├── projects/<projekt>/
│   ├── goal.md
│   ├── src/
│   ├── tests/
│   ├── scripts/{start,test}.{ps1,sh}       # po etapie Wdrożeniowca
│   ├── docs/business/{context.md,research.json}
│   ├── docs/architecture.md
│   ├── docs/tasks/
│   ├── docs/sprints/{sprint-0001.md,sprint-0001.json}
│   ├── docs/summary-sprint1.md
│   ├── docs/feedback.md                    # Twoje uwagi, dopisuj na końcu
│   ├── docs/feedback/{feedback-0001.md,feedback-0001.json}
│   ├── docs/application-version.json
│   ├── docs/run.md
│   └── .factory/
│       ├── state.json
│       ├── deployment.json
│       ├── project.lock
│       ├── runtime/<session>/{logs.jsonl,console.log,ack.json,stop.request}
│       ├── runtime/<session>/host/          # prywatne pliki supervisora, bez blokowania build output
│       ├── runtime/<session>/reviews/<id>.json
│       └── history/{events,ba,architect,developer,qa,reviewer,deployer,loganalyst}.jsonl
├── workspaces/<projekt>/<zadanie-lub-etap>/attempt-<numer>-<id>/
└── orchestrator/{SoftwareFactory.Core,SoftwareFactory.Cli,SoftwareFactory.Tests}/
```

Źródłem prawdy jest `.factory/state.json`. Widoki Markdown/JSON są publikowane przez hosta. Zmiany kodu i metadanych starego `SoftwareFactory` nie są potrzebne.

- Walidowany DAG: bez cykli, nieznanych zależności, duplikatów, pustych kryteriów i braku komend.
- W jednym projekcie może pracować jednocześnie do **5 deweloperów**. `maxParallelDevelopers` określa wspólny limit dla ról Developer i Frontend Developer. Parametr `--parallel 1` przywraca pracę po kolei, a `--parallel 2` do `--parallel 5` ustala limit na jedno uruchomienie. Starsze ustawienia 6–16 w pliku konfiguracji są ograniczane do 5.
- Host wybiera niezależne zadania z bieżącego sprintu. Czeka na przyjęcie wszystkich zależności oraz zwolnienie zadeklarowanych plików i katalogów. Gdy deweloper przekazuje pracę do testów, wolne miejsce może zająć kolejne zadanie. QA sprawdza jednego kandydata naraz, a inne zadania mogą być w implementacji lub recenzji. Przy limicie większym niż 1 host dopuszcza do dwóch dodatkowych zadań na etapach po implementacji.
- Każda próba ma własną kopię źródeł. Scalanie z projektem odbywa się po kolei. Jeśli dwa zadania zmienią ten sam plik poza deklarowanym zakresem w trybie pełnego dostępu, host chroni już przyjętą wersję. W ramach `maxAttempts` wraca do dewelopera z jej aktualną treścią, odtwarza pozostałe bezkonfliktowe zmiany i powtarza weryfikację, QA i recenzję. Automatyczne ponowienie dotyczy tylko rozpoznanych zmian z tego samego przebiegu.
- Każda próba ma świeży snapshot. Zadania implementacyjne zapisują tylko swoje `ownedPaths` w src/tests/docs; `docs/business`, `docs/sprints`, `docs/summary-sprint*`, `docs/feedback/` i `docs/application-version.json` są metadanymi hosta, a `docs/feedback.md` plikiem użytkownika. Nie są publikowane ze zmian Developera. Wdrożeniowiec zapisuje tylko scripts i docs/run.md.
- SHA-256 wykrywa zmianę integrowanych plików od snapshotu. Undo cofa manifest przy nieudanej integracji i pozwala odzyskać go po awarii.
- `bin`, `obj`, `node_modules`, `dist`, `build`, `.git`, `.factory`, `.pi`, `coverage`, `.next`, `App_Data`, `.artifacts`, `test-results`, `playwright-report`, `docs/tasks`, `docs/sprints` są pomijane w snapshotach. Nie umieszczaj tam trwałych źródeł.
- Uwaga QA/review lub niezerowy exit code komendy zadania powoduje poprawki (`maxAttempts` na sprint). Nieznane błędy transportu/systemu/timeouty oraz błędy BA wymagają jawnego ponowienia.
- Po odrzuceniu jakościowym powstaje nowy workspace: host przywraca poprzedni odrzucony kod i testy QA po kontroli własności i konfliktów z zaakceptowaną bazą. Developer dostaje skumulowane uwagi oraz otwarte tickety bug. Nie tracimy wcześniejszych testów przez odtwarzanie całego zadania od zera. Timeouty/nieznane efekty uboczne nie są automatycznie ponawiane.

Agent może konsultować się przez JSON `status=needsInput`, `messages:[{to,body}]`. Host wymaga angielskiego w komunikacji między agentami (odpowiedzi, konsultacje zakresu i przekazania techniczne); nie tłumaczy danych właściciela ani nie zmienia języka zamówionych treści. Host zapisuje sent/delivered, uruchamia konsultację tylko do odczytu i zwraca skorelowaną odpowiedź. To komunikacja między turami, nie bezpośredni czat. Limit: 8 wiadomości na turę i `maxConversationRounds` tur; konsultacje nie delegują dalej.

W `factory/projects/<projekt>/.factory/history/` obok historii ogólnej są dwa osobne pliki JSONL:

- `agent-messages.jsonl` (`history --messages`): czas, sprint, zadanie, nadawca, odbiorca, treść, cel i `replyTo`; jeden rekord na wiadomość, również dla konsultacji zakresu i przekazań do QA/Reviewera. `--agent` filtruje oba kierunki.
- `token-usage.jsonl` (`history --tokens`): czas, sprint, zadanie, agent, cel wywołania, model/provider (gdy dostępne), `invocationId`, liczniki wejścia/wyjścia/cache, `totalTokens`, a w nowych rekordach również `costUsd` i `costFromProvider` z Pi. Zapis obejmuje odpowiedzi modelu oraz dostępne dane o użyciu narzędzi, podsumowaniach kontekstu i podgrzewaniu cache, bez treści promptów. `reported: false` dotyczy braku liczników tokenów; `null` oznacza brak danej wartości, nie zero. `reasoningTokens` jest częścią `outputTokens`; nie sumuj jej drugi raz. Panel pokazuje koszt i tokeny per projekt i zadanie, korzystając także z kwot w starszych zdarzeniach Pi. Nie jest to faktura dostawcy, a odczyt historii nie wykonuje dodatkowych wywołań modelu.

Osobne pliki powstają przy nowych zdarzeniach; dotychczasowa historia pozostaje bez zmian. Nie umieszczaj sekretów w wiadomościach.

Historia JSONL zawiera id/runId/sprintId/time/taskId/role/kind/data, publiczne prompty i odpowiedzi, narzędzia, komendy i statusy. Prywatne bloki thinking/signatures są usuwane; Pi pracuje z `--no-session`. Przy działającej aplikacji dochodzą app.stdout/app.stderr, PID-y i wyniki health-checków. `status` pokazuje zapisany stan, nie jest niezależnym health-checkiem.

## Bezpieczeństwo i granice

**To zaufany lokalny runner, nie sandbox OS.** Wymagane jest dedykowane konto/VM/kontener bez sekretów produkcyjnych i bez uprawnień administratora. Bash, MSBuild i skrypty npm mogą wykonywać dowolny kod i operacje sieciowe. Wyłączenie automatycznie odkrywanych rozszerzeń, zwykłych serwerów MCP i kontekstu Pi nie jest izolacją systemową.

`start` jest świadomą zgodą na cały lokalny proces, w tym komendy wygenerowane później przez agentów. Jeżeli chcesz przejrzeć plan przed wykonaniem, użyj zaawansowanego `plan` i `run` zamiast automatycznego `start`. Żaden tryb sam nie realizuje push/PR/produkcji, ale nie mamy OS-owego mechanizmu uniemożliwiającego złośliwemu kodowi sieć.

Historia może zawierać kod i dane wrażliwe z stdout/stderr/promptów; to nie uniwersalny filtr sekretów. Zabezpiecz katalogi i retencję. Source citations i exit code 0 nie gwarantują prawdziwości researchu ani kompletności testów.

Host odrzuca symlinki/junctions i traversal w swoich operacjach. Nie edytuj projektu kanonicznego podczas run/start. Undo nie cofa instalacji, baz danych, zewnętrznych efektów poleceń ani dowolnych zapisów skryptów poza manifestem. Nie uruchamiaj kilku projektów na tych samych portach. Kontrolowane Ctrl+C czyści procesy; brutalne zabicie factory/systemu może zostawić usługi — nie zabijamy ich potem tylko na podstawie starego PID, aby nie uszkodzić obcych procesów.

Kody wyjścia: 0 sukces, 1 błąd komendy/konfiguracji, 2 implementacja blocked lub oczekujący cleanup stop, 130 anulowanie/Ctrl+C. Po zwykłym zatrzymaniu aplikacji stan implementacji pozostaje completed, runtime przechodzi na stopped. Sukces oddzielnego launch/start wymaga potwierdzenia HTTP READY wszystkich usług przez supervisor, a nie tylko odbioru handshake `starting`. Awaria startu zwraca kod 1; późniejsze błędy już działającej aplikacji pozostają widoczne w status/logs.

## Oceny agentów

W panelu wybierz **Oceny agentów** (`#/evals`). Każde zalogowane konto ma dostęp do wyników wszystkich projektów. Widok odświeża się co 15 sekund. Wybierz rolę i okres 7, 30 lub 90 dni. Dla ocen online możesz wybrać projekt. W widokach **Online** i **Testy z modelem** możesz też wybrać model, żeby zobaczyć jego wyniki i trend. Na wykresie wskaż dzień lub użyj strzałek. Rozwiń wynik, żeby sprawdzić ocenione kryteria.

| Widok | Skąd pochodzą wyniki |
|---|---|
| Online | Nowe wywołania w orkiestratorze i wyniki weryfikacji zmian. Tryb obserwacji nie wywołuje dodatkowego modelu i nie blokuje sprintu. |
| Testy offline | Scenariusze regresji z przygotowanymi odpowiedziami. Sprawdzają współpracę koordynatora i mechanizmu oceniania bez zużywania tokenów. |
| Testy z modelem | Te same zadania i kryteria dla prawdziwych modeli skonfigurowanych w Factory. Wymagają osobnego uruchomienia z jawną zgodą na koszt. |

W katalogu `SoftwareFactory.v2` wykonaj `.\factory eval` (Linux `./factory.sh eval`). Pełne `dotnet test SoftwareFactory.v2.slnx` także zapisuje wyniki scenariuszy offline przy standardowej kompilacji w repozytorium. Do uruchomienia tylko tych scenariuszy w xUnit służy filtr `--filter FullyQualifiedName~ReplayUsesCoordinatorAndPublishesOnlySyntheticResults`.

Opcjonalne `.\factory eval --live --allow-exec` (Linux `./factory.sh eval --live --allow-exec`) zużywa tokeny Pi. Każdy z sześciu przypadków dostaje osobny katalog tymczasowy, syntetyczny kod, narzędzia odczytu i limit dwóch minut. Reviewer ocenia walidację ceny, QA ocenia wyniki testów rabatu, a Deployer planuje podgląd API. Dla każdej roli są dwa przypadki o przeciwnych oczekiwanych decyzjach. Kryteria pozostają poza katalogiem agenta. Ocena sprawdza m.in. decyzję i wskazanie dowodu w odpowiedzi. Wynik polecenia `eval` to 0 po zaliczeniu całego zestawu lub 2, jeśli któryś przypadek nie przeszedł albo wystąpił błąd wykonania scenariusza.

**Jak czytać trend.** Jednostką jest ocena. Wynik to liczba zaliczonych ocen podzielona przez sumę zaliczonych i niezaliczonych. Błędy wykonania i przypadki bez oceny, np. zgłoszone blokady, mają osobne liczniki. Wykres dzienny używa UTC. Brak danych pozostawia przerwę. Okres podsumowuje wszystkie oceny, więc dni z większą liczbą ocen mają większy wpływ.

Online sprawdzamy format i spójność odpowiedzi oraz wybrane wymagania roli, np. wskazanie rzeczywistych zdarzeń przez Log Analyst, plan podglądu QA i zgodność akceptacji QA z zaobserwowanymi wynikami Playwright. Poprawnie sformułowana odmowa może zaliczyć kontrolę odpowiedzi. Osobna ocena zmiany developera obejmuje zakres plików, kontrole hosta, QA i przegląd przed integracją. Jedno zadanie może więc wygenerować kilka ocen. Wysoki odsetek zaliczeń nie gwarantuje poprawności merytorycznej wszystkich decyzji. Model w szczegółach pochodzi z konfiguracji roli.

Historia online trafia do `factory/projects/<projekt>/.factory/history/agent-evals.jsonl`, a wyniki zestawów testowych do `factory/evals/results/test.jsonl` i `live.jsonl` w katalogu fabryki odczytywanym przez panel. Pliki wynikowe są pomijane przez Git. Widok korzysta z ostatnich 4 MiB każdego pliku i pokazuje szczegóły 50 ostatnich wyników. Self Fix korzysta z historii monitora (do 60 wpisów). Panel sygnalizuje uciętą lub niekompletną historię. Uruchomienia na innych maszynach nie są automatycznie synchronizowane.

## Weryfikacja i rozwój

```sh
dotnet build SoftwareFactory.v2.slnx --configuration Release
dotnet test SoftwareFactory.v2.slnx --configuration Release
```

Testy obejmują deterministycznych agentów, rzeczywiste procesy Node z atrapą Pi RPC, prawdziwe dotnet build/run i lokalny serwer HTTP do sprawdzenia gotowości, zajętego portu oraz sprzątania procesów. Nie używają płatnego modelu ani nie potwierdzają jakości researchu/generacji rzeczywistego AI. Pełny płatny przebieg nowych ról nie został uruchomiony w ramach implementacji.

Dalszy backlog: [docs/IMPLEMENTATION-PLAN.md](docs/IMPLEMENTATION-PLAN.md). Najważniejsze kolejne kroki: sandbox runner, kontrolowany E2E z modelem i budżetem, scheduler bez barier partii, Git worktree i dashboard React. Produkt factory pozostaje programem konsolowym.
