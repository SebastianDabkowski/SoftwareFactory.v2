# Plan implementacji SoftwareFactory.v2

## Cel i zasady

Lokalny program konsolowy w C#, który na podstawie celu tworzy backlog, uruchamia agentów, umożliwia im konsultacje, weryfikuje wyniki i zachowuje audyt. Preferowane produkty: backend C# i frontend React/TypeScript. Krótka droga do działającego MVP, małe zadania, równoległa praca po ustaleniu kontraktów, brak fikcyjnych PASS.

Inspiracje z v1: osobny proces Pi, role, komunikacja przez hosta, historia, bramki jakości, ograniczone poprawki i jawne blokady. Świadomie nie przenosimy rozbudowanego procesu biznes/stage/deployment do pierwszej wersji v2.

## Zrealizowany backlog

| ID | Zadanie | Zależności | Wynik / kryterium odbioru | Status |
|---|---|---|---|---|
| V2-001 | Rozwiązanie C# i struktura factory | — | Core, CLI, Tests, katalogi agents/projects/workspaces/orchestrator, .NET 10 LTS | Gotowe |
| V2-002 | Definicje czterech agentów | V2-001 | architect.md, developer.md, qa.md, reviewer.md; wspólny kontrakt JSON, C#/React jako preferencja | Gotowe |
| V2-003 | Projekty, stan i zadania | V2-001 | Cel, trwały state.json, Markdown/JSON zadań, zapis atomowy, blokada projektu, status/history CLI | Gotowe |
| V2-004 | Transport Pi RPC | V2-002 | Oddzielne procesy, UTF-8 JSONL, akceptacja promptu != koniec, oczekiwanie na agent_settled, timeout/abort/shutdown, Windows shim | Gotowe |
| V2-005 | Audyt i historia ról | V2-003, V2-004 | Publiczne prompty/odpowiedzi/narzędzia/statusy, runId/taskId, poprawne JSONL przy współbieżności, usunięcie thinking | Gotowe |
| V2-006 | Komunikacja zespołu | V2-004, V2-005 | needsInput, adresowanie ról, sent/delivered, replyTo, konsultacje read-only, limit tur i wiadomości | Gotowe |
| V2-007 | Planowanie od celu | V2-003, V2-004 | Architect tworzy DAG, kontrakty, kryteria, ownedPaths i komendy; walidacja cykli/ścieżek; ręczny import planu | Gotowe |
| V2-008 | Izolacja workspace’ów i scheduler | V2-007 | Osobne snapshoty każdej próby, równoległe niezależne zadania, serializacja nakładającej się własności, blokowanie potomków błędnych zadań | Gotowe |
| V2-009 | Quality gates i poprawki | V2-008 | Developer → host checks → QA → host checks → Reviewer; jawne approved, limity prób, brak automatycznego replay timeoutów | Gotowe |
| V2-010 | Integracja i odzyskiwanie | V2-009 | SHA-256, wykrycie konfliktu, undo manifestu, komendy na projekcie kanonicznym, odzyskanie po awarii, końcowa weryfikacja | Gotowe |
| V2-011 | Testy automatyczne | V2-004…010 | Workflow, zależności, współbieżność, błędy, komunikaty, blokady, rollback, prawdziwe procesy i atrapa RPC bez tokenów | Gotowe |
| V2-012 | Instrukcja i przykład C#/React | V2-011 | README z komendami i ograniczeniami, gotowy plan Tasks MVP do importu, doctor bez wywołania modelu | Gotowe |
| V2-017 | Git worktree, commity i lokalny merge | V2-008, V2-010 | Osobny worktree i gałąź na próbę, opisane commity po zmianach Developera, QA i Deployera, weryfikacja po scaleniu, sprzątanie zakończonych prób i zachowanie historii w lokalnym repozytorium projektu. Bez automatycznego push. | Gotowe |

„Gotowe” odnosi się do funkcji kodu i testów tej implementacji, nie do produkcyjnego wdrożenia ani potwierdzonej jakości aplikacji generowanej przez płatny model.

## Jak fabryka dzieli cel na szybkie zadania

1. **Architect** definiuje minimalny zakres i kontrakty API/UI, zapisuje założenia. Nie buduje od razu platformy mikroserwisowej.
2. Bootstrap/wspólne kontrakty mają jednego właściciela. Jeśli wymagają implementacji, są oddzielnym zadaniem poprzedzającym resztę.
3. **Backend Developer**: `src/backend`, `tests/backend`; **Frontend Developer**: `src/frontend`. Obaj są instancjami roli `developer`, nie dwiema sztywno zaszytymi rolami. Pracują równolegle, gdy kontrakt jest ustalony.
4. Każde zadanie ma ograniczony zakres, zależności, pozytywne i negatywne kryteria, prawdziwe komendy i konkretne ścieżki. Weryfikacja zadania nie może zależeć od plików, które powstaną dopiero później.
5. **QA** weryfikuje kryteria, uzupełnia testy w zakresie własności zadania; **Reviewer** sprawdza faktyczny kod read-only.
6. Zadanie integracyjne zależy od backendu i frontendu. Na końcu regresja całego projektu i instrukcja uruchomienia.
7. Niepowodzenie nie odblokowuje zależności. Limitowane poprawki, jednoznaczny blocker zamiast nieskończonego „jeszcze pracuję”.

Przykład: `examples/todo-plan.json` — task-101 API i task-102 React równolegle, potem task-103 HTTP integration + runbook. Jest to plan, nie kod wcześniej wygenerowanej aplikacji.

## Rozszerzenie: BA, Wdrożeniowiec i prosty start — zrealizowane

| ID | Zadanie | Kryterium odbioru | Status |
|---|---|---|---|
| V2-023 | BA przed architekturą | Research porównywalnych aplikacji, jawne źródła i ograniczenia, host publikuje docs/business/context.md i research.json, kontekst trafia do Architecta i zadań | Gotowe |
| V2-024 | Wdrożeniowiec po implementacji | Osobny snapshot, tylko scripts/ i docs/run.md; start/test dla PowerShell i Bash; host wykonuje test script, Reviewer zatwierdza, host integruje i ponawia testy | Gotowe |
| V2-025 | create → goal.md → start | Tworzenie bez podania celu, odczyt najnowszego goal.md, blokada pustego szablonu i niejawnej zmiany wykonanego celu, jedna zgoda na cały lokalny przebieg, pozycyjne nazwy i launchery | Gotowe |
| V2-026 | Nadzorowany lokalny runtime | Bezpośrednie procesy usług, loopback HTTP readiness, odmowa zajętego portu, logi/PID-y, stop wszystkich własnych procesów po Ctrl+C lub awarii | Gotowe |
| V2-027 | Kompatybilność i regresja | Stare docs/goal.md i state.json działają; stare plan/run pozostają etapami zaawansowanymi; testy nowych etapów, CLI i prawdziwych procesów HTTP | Gotowe |
| V2-028 | Tickety typu bug po odrzuceniu QA/review | Powiązanie z zadaniem, pełne uwagi, trwały JSON/Markdown, Open → InProgress → Resolved dopiero po weryfikacji i integracji; bugs CLI oraz import dawnych odrzuceń QA bez modelu | Gotowe |
| V2-029 | Przyrostowe poprawki bez utraty testów | Nowy workspace z odrzuconym kodem/testami, kontrola ownedPaths i konfliktów SHA, zachowane uwagi i tickety przy --retry-failed, rozpoznanie starszych workspace’ów QA, brak przywracania danych runtime | Gotowe |
| V2-030 | Automatyczne sprinty MVP i poprawek | Porcje dependency-ready MVP, priorytet bugów, automatyczny kolejny sprint po wyczerpaniu prób, maxSprints/maxTasksPerSprint, brak replay awarii infrastruktury, trwały wynik i sprints CLI | Gotowe |
| V2-031 | Regresja po ukończeniu MVP | Niezerowa końcowa weryfikacja tworzy bug hosta i repair-* w zakresie zadeklarowanych źródeł; następny sprint przechodzi pełne gates bez przebudowy zaakceptowanych zadań | Gotowe |
| V2-032 | Sprinty naprawcze skryptów | Reviewer/host tworzy bug wdrożenia; odtworzenie odrzuconych skryptów, kolejny sprint Deployer/review/test, powiązanie zdarzeń i ticketów ze sprintId | Gotowe |
| V2-033 | Czytelne raporty i wersje po sprincie | docs/summary-sprintN.md: rzeczywiste zadania/zmiany, QA/review, komendy/exit code, blokady, demo i backlog; wersja źródeł SHA-256 bez sztucznych bumpów; bez fikcyjnego historycznego URL/wersji | Gotowe |
| V2-034 | Trwała skrzynka feedbacku | Jeden docs/feedback.md; odczyt nowych uwag przed sprintem, decyzja per uwaga, walidowany append backlogu, znacznik dopiero po commit; dopiski podczas analizy zachowane jako nieprzeczytane; recovery bez duplikacji | Gotowe |
| V2-035 | Sprint z widocznym efektem | Read-only refinement Architekta dobiera spójny zakres API/UI/testy pod cel demonstracyjny; twardy limit, zależności, priorytet bugów i brak zmian zaakceptowanych zadań; uwagi trafiają do Dev/QA/Reviewer | Gotowe |
| V2-036 | Powiązanie raportu z runtime | Wersja/URL/time dopiero po rzeczywistym readiness, Stopped/Failed po zakończeniu, odróżnienie URL konfiguracji i poprzedniej wersji; sprints --sync dla dawnych raportów bez modelu | Gotowe |
| V2-037 | Handoff prób wrapperów przed review | Deployer needsVerification + launchVerification, skończony verify-launch.mjs wykonywany przez host przed Reviewerem i po integracji; brak automatycznej akceptacji blocked; bezpieczny checkpoint skryptów i jawne wznowienie legacy; deadline obejmuje stdout/potomków, Windows Job Object / Linux setsid, błąd 125 po wykryciu osieroconych procesów; niezależne gates i otwarte bugi | Gotowe |
| V2-038 | LogAnalyst i bugi z runtime | Read-only agent, nowe podejrzane stdout/stderr zamiast SQL/HTTP 200, walidacja realnych ID, deduplikacja sygnatur, znane zadanie lub bounded repair-*; domyślnie do 3 wywołań/sesję, interwał/deadline, brak automatycznego płatnego replay awarii; jawny analyze-logs; bez zamykania/zmiany żywej aplikacji | Gotowe |
| V2-039 | Oddzielny supervisor aplikacji | start/launch wraca do terminala po potwierdzeniu odbioru, Windows osobna konsola / Linux setsid, --foreground dla dawnego trybu; status/logs/bugs podczas pracy; stop dla konkretnej sesji z PID+start time, brak zabijania obcych procesów, zachowane HTTP readiness i cleanup; test prawdziwego launch/HTTP/stop bez modelu | Gotowe |
| V2-040 | Brak blokad DLL przy działającej fabryce | Launchery używają niezmiennego cache wg hasha źródeł i osobnych build/intermediates zamiast dotnet run do wspólnego bin; brak rebuild przy niezmienionych źródłach i brak fallback po błędzie kompilacji; supervisor dostaje prywatny host bundle; regresja z blokadą DLL, ścieżką ze spacjami i rzeczywistym launcher → HTTP → status → stop bez modelu | Gotowe |

Pełny nowy przebieg: BA → Architect → kolejne sprinty MVP/poprawek (Developer/QA/Reviewer → końcowe testy → Wdrożeniowiec/review/test skryptów) → host publikuje Stage i uruchamia Dev. Domyślnie obowiązuje do 6 zadań i 3 prób na zadanie w sprincie. Liczba sprintów jest domyślnie nieograniczona. Architect dobiera zakres do demonstracyjnego efektu, nie do wypełnienia liczby slotów. Nowe uwagi z docs/feedback.md są analizowane przed sprintem; raporty powstają w docs/summary-sprintN.md. Następne sprinty powstają bez --retry-failed dla znanych odrzuceń jakościowych; infrastruktura, timeouty i przerwania wymagają świadomego wznowienia. Limit iteracji nie jest budżetem finansowym. Problemy zajętego portu/runtime nie powodują automatycznej przebudowy kodu. BA używa bash do faktycznego pobierania publicznych stron, jeśli to możliwe; przy braku sieci musi jawnie zgłosić desk research. Host waliduje format cytowań, nie certyfikuje prawdziwości tez. Wdrożeniowiec nie uruchamia niekontrolowanych usług podczas generacji. Przygotowuje skończone próby wrapperów (launchVerification), wykonywane przez host PRZED review; dopiero właściwe trwałe uruchomienie następuje po bramkach jakości. Status blocked nie jest ukrytą zgodą ani obejściem testów. To nadal nie jest sandbox ani deployment produkcyjny.

Najkrócej na Windows: `.\create projekt`, edycja `factory/projects/projekt/goal.md`, `.\start projekt`, potwierdzenie `tak`. Aplikacja dostaje osobny supervisor; Ctrl+C w jego oknie lub `factory stop projekt` kończy sesję aplikacji. Terminal fabryki pozostaje wolny. `factory launch projekt` uruchamia zaakceptowaną aplikację bez generowania kodu, opcjonalny LogAnalyst triage’uje stdout/stderr w granicach jawnego limitu. Na Unix: `./factory.sh create projekt` i `./factory.sh start projekt`.

## Następny backlog (niezaimplementowany)

| Priorytet / ID | Zadanie | Zależności | Kryterium odbioru |
|---|---|---|---|
| P0 / V2-013 | Dedykowany sandbox runner | V2-010 | Kontener/VM/oddzielny użytkownik, ograniczony filesystem, egress, limity CPU/RAM/procesów, brak sekretów hosta; testy prób ucieczki |
| P0 / V2-014 | Jeden kontrolowany E2E z prawdziwym modelem | V2-013 | Mały cel C#/React, ustalony budżet, rzeczywiste build/unit/integration, ręczny przegląd i raport kosztów; bez prod/push |
| P1 / V2-015 | Ciągły scheduler zamiast barier partii | V2-008 | Zwolniony slot natychmiast pobiera kolejne gotowe zadanie; test braku starvation, limity osobno dla modeli i komend |
| P1 / V2-016 | Budżet tokenów i kosztów | V2-005 | Usage per rola/zadanie/projekt, twardy budżet przed kolejną turą, jawna pauza; bez deklarowania kosztu na podstawie zgadywania |
| P1 / V2-018 | Retencja i redakcja sekretów | V2-005 | ACL/permissions, konfigurowalna retencja, redakcja znanych formatów sekretów w narzędziach/logach; testy regresji |
| P1 / V2-019 | Checkpointy pełnych sesji i interaktywny wybór bazy poprawki | V2-009, V2-029 | Ponad gotowe checkpointy plików: podgląd różnic, wybór fresh/rework i bezpieczne wznawianie kontekstu sesji bez automatycznego powielania zewnętrznych efektów |
| P2 / V2-020 | Dashboard React + read-only API ASP.NET | V2-005, V2-018 | Lista projektów, DAG, zdarzenia live, komunikacja i artefakty; bez automatycznego wykonywania z GET |
| P2 / V2-021 | Browser E2E Playwright | V2-013 | Rzeczywisty browser, izolowany backend/test data, raporty i screenshoty; blokada bez dostępnej przeglądarki |
| P2 / V2-022 | PR/CI i deployment approvals | V2-017, V2-013 | Oddzielna zgoda na push/PR/merge i osobna na środowisko wdrożenia; rzeczywiste SHA/CI i rollback |

## Weryfikacja implementacji

```sh
dotnet build SoftwareFactory.v2.slnx
dotnet test SoftwareFactory.v2.slnx
dotnet run --project factory/orchestrator/SoftwareFactory.Cli -- doctor
```

Testy nie kontaktują się z modelem. Atrapa RPC jest jawnie nazwana `FakePi.mjs` i sprawdza transport/procesy, nie udaje wykonania projektu przez AI. Testy deterministycznych agentów sprawdzają scheduler i bramki. Osobne testy uruchamiają prawdziwe komendy dotnet.
