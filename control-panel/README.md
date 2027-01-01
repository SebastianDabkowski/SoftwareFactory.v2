# SoftwareFactory.v2 — panel operacyjny

## Wersje aplikacji

Po udanym sprincie fabryka zapisuje źródła, plan uruchomienia, opis i wyniki testów. Wersja pośrednia wymaga zaakceptowanych zadań i udanego startu na czystej kopii. Jeśli projekt nie ma jeszcze planu uruchomienia, Deployer przygotowuje go do sprawdzenia przez Reviewera. Może to wymagać dodatkowych wywołań modeli. Brak działającej aplikacji na wczesnym etapie nie zatrzymuje kolejnych sprintów.

1. Pod tablicą **Zadania i błędy** rozwiń panel **Wersje aplikacji**. Wybierz wersję i sprawdź, z którego sprintu pochodzi. Licznik pokazuje zaliczone testy spośród wykonanych. Pominięte widać osobno. Przy wynikach z zadań panel zaznacza zakres weryfikacji.
2. Wybierz **Wdróż na Stage** albo **Wdróż na Prod**. Potwierdź wersję i środowisko. Dostęp do Prod ma administrator. Przed zmianą wersji sprawdź zgodność schematu danych. Wybór starszego kodu nie cofa migracji.
3. W **Środowiskach aplikacji** skrót przy Dev wskazuje sprawdzone wydanie, a skrót przy Stage przenosi przypisaną tam wersję na Prod. **Uruchom** przywraca przypisaną wersję. **Zatrzymaj** dotyczy tylko wybranego środowiska. Zmiana wydania może spowodować krótką przerwę w tym środowisku.

QA używa adresu `/app/<projekt>/dev/`. Stage działa pod `/app/<projekt>/stage/`, a Prod pod `/app/<projekt>/`. Każde środowisko ma własną sesję, dane i oddzielny wolumen zarządzanego PostgreSQL. Przy zmianie wersji pozostają dane docelowego środowiska. Dev i sprint korzystają z innej blokady niż Stage i Prod.

W API listę `releases` zwraca `GET /api/projects/{name}`. Żądanie `POST /api/projects/{name}/actions` wymaga uwierzytelnienia i nagłówka `X-Factory-Request: 1`. Przy wdrożeniu podaj `action` równą `stage-launch` albo `production-launch`, identyfikator `releaseId` oraz `confirmExecution: true`. Do zatrzymania służą `stage-stop` i `production-stop`. W CLI użyj na przykład `factory stage-launch demo --release <id> --allow-exec` lub `factory production-launch demo --release <id> --allow-exec`.

Na Linuksie ustaw `FACTORY_RELEASE_USER_SERVICE=1` dla panelu, jeśli wydania mają przeżyć restart usługi panelu. Konto uruchamiające fabrykę potrzebuje aktywnego menedżera usług użytkownika systemd z włączonym lingeringiem, `XDG_RUNTIME_DIR` i `DBUS_SESSION_BUS_ADDRESS`. Ustaw `FACTORY_RELEASE_BROWSER_ROOT` na katalog ze stałą instalacją `node_modules/playwright` i zainstaluj Chromium dla tego konta. Uruchomione wydania pozostają w oddzielnych usługach użytkownika do zatrzymania lub restartu serwera.

### Przywracanie Stage po restarcie VPS

Usługa `softwarefactory-stage-restore.service` używa aktywnej wersji CLI. Podejmuje jedną próbę na sesję i rozruch Linuksa. Uruchamia wyłącznie poprzednio działające Stage z potwierdzeniem gotowości oraz zachowanym wydaniem i danymi. Pomija zatrzymane sesje i polecenia zatrzymania. Zachowuje działające aplikacje, sprinty i Prod. Przy brakującym wydaniu lub niezgodnych danych sprawdź dziennik usługi oraz logi projektu.

W układzie katalogów OVH ustaw publiczny adres w `factory.json` lub przez `FACTORY_PUBLIC_ORIGIN` w konfiguracji usługi, sprawdź lingering konta `factory` i ścieżkę do instalacji Playwright. Po wdrożeniu CLI z poleceniem `stage-restore` uruchom z katalogu `control-panel`:

```bash
sudo install -m 755 deploy/restore-stage.sh /opt/softwarefactory/restore-stage.sh
sudo install -m 644 deploy/softwarefactory-stage-restore.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now softwarefactory-stage-restore.service
sudo journalctl -u softwarefactory-stage-restore.service -b
```

W celu sprawdzenia jednego projektu użyj `stage-restore --project NAZWA --root KATALOG_FABRYKI --allow-exec` w CLI z tym samym środowiskiem. Przy błędzie po rozpoczęciu przywracania kolejna próba w tym samym rozruchu wymaga ręcznego uruchomienia Stage w panelu.

## Potrzeby projektu

Żeby zgłosić usterkę, wybierz **Potrzeby projektu → Błąd**, podaj tytuł i opis, a następnie wyślij zgłoszenie. Ta sama obsługa działa w oknie **Dodaj zgłoszenie → Błąd**. Panel co 5 sekund sprawdza kolejkę. Gdy projekt jest gotowy i jest miejsce w kolejce, fabryka zatrzymuje jego Dev, jeśli działa, i zleca agentom analizę. Stage i Prod pozostają niezależne. Analiza i naprawa zużywają płatne tokeny.

Podczas trwającego sprintu zgłoszenie czeka na najbliższe planowanie. Kilka oczekujących zgłoszeń może zostać przetworzonych razem. Panel zapamiętuje zlecenie po restarcie i pomija błędy już przejęte przez sprint. Projekt zablokowany, oczekujący na odpowiedź lub bez pierwszego planu wymaga wcześniejszego wznowienia, odpowiedzi lub pierwszego uruchomienia. Zwykłe zadania i komentarze nie wywołują automatycznego startu.

Między stanem projektu a jego celem rozwiń panel **Potrzeby projektu**. W polu **Opis potrzeby** opisz oczekiwany efekt (do 3000 znaków) i wybierz **Dodaj do analizy**. Zwinięcie panelu zachowuje wpisany tekst. Nie wpisuj haseł ani danych dostępowych. Ponowne wysłanie tego samego oczekującego opisu zwraca ten sam wpis. Samo zgłoszenie nie zwiększa liczby zadań na tablicy.

Przy kolejnym planowaniu Architekt konsultuje zakres z BA. BA określa cel biznesowy, wymaganie i kryterium akceptacji. Po walidacji planu fabryka uzupełnia cel i wymagania oraz łączy potrzebę z pasującymi zadaniami lub dodaje nowe. Zespół podejmuje je zgodnie z zależnościami i dostępnością. **Historia potrzeb** pokazuje uzasadnienie, pytania o szczegóły i powiązane zadania. Przyjęcie potrzeby oznacza zgodę na realizację. Postęp prac można sprawdzić na tablicy.

W trakcie sprintu zgłoszenie czeka na kolejne planowanie. Dla projektu z gotowym planem lub zakończonego panel może automatycznie uruchomić płatne wywołania agentów. Jeśli działa Dev, zgłoszenie czeka na jego zatrzymanie. Projekt zablokowany wymaga usunięcia blokady i wznowienia. W trakcie aktualizacji starszy proces kończy pracę bez przejmowania nowych potrzeb. Przetworzy je kolejny przebieg na zaktualizowanym silniku.

## Słownik domenowy

W szczegółach projektu pod decyzjami ADR otwórz **Słownik domenowy**. Wyszukaj pojęcie, inną nazwę lub fragment definicji. Numer ADR prowadzi do decyzji, w której użyto tego pojęcia. **Otwórz Markdown** pokazuje dokument `docs/domain-glossary.md`.

Architekt zakłada słownik podczas planowania projektu, a w starszych projektach przy kolejnym planowaniu sprintu. Uzupełnia definicje na podstawie wymagań i ustaleń z analitykiem biznesowym. Nowe decyzje muszą zawierać nazwy ze słownika. Wcześniejsze ADR-y pozostają bez zmian.

Gdy projekt jest wolny, możesz wybrać **Aktualizuj słownik** i potwierdzić koszt pracy analityka i Architekta. Aktualizacja nie uruchamia sprintu.

## Design system projektu

Po analizie biznesowej agent Design System sprawdza styl i kolory w celu projektu oraz istniejącym interfejsie. Jeśli czegoś brakuje, otwórz **Sterowanie** w szczegółach projektu. Wpisz preferencje, np. „jasny interfejs, granat i turkus, zwarte tabele”, albo „wybierz za mnie”. Kliknij **Zapisz odpowiedź**, a potem **Start sprintu**. Sam zapis nie uruchamia modelu.

W sekcji **Wymagania projektu → Design system** znajdziesz opis, próbki kolorów i zasady stosowania komponentów. Agenci korzystają z tych samych wymagań przy kolejnych zadaniach i poprawkach. Fabryka przechowuje opis w `docs/business/design-system.md` w katalogu projektu.

## Funkcje panelu

[Oceny agentów](../README.md#oceny-agentów) są dostępne dla wszystkich zalogowanych użytkowników pod `#/evals`. Panel pobiera wyniki z `GET /api/evals` co 15 sekund podczas oglądania strony. Parametry to `mode` (`online`, `test`, `live`), `days` (7, 30 lub 90) oraz opcjonalne `role`, `model` (online i live) i `project` (tylko online). Domyślnie pokazuje 30 dni pracy online. Odczyt nie uruchamia agentów.

Osobna aplikacja React/TypeScript + ASP.NET Core (.NET 10). Panel korzysta z istniejących danych v2; nie zmienia orkiestratora, definicji agentów ani istniejących projektów podczas odczytu. Sterowanie korzysta z istniejących poleceń CLI i protokołu supervisora.

- **Przegląd i projekty:** stan procesu fabryki, liczba i ostatni sprint, wersja źródeł oraz stan uruchomionej aplikacji. W szczegółach: typ i wynik każdego sprintu, daty, zadania, wersja, cel i zgłoszenia.
- **Szczegóły projektu:** sterowanie u góry, potem stan i adresy aplikacji, zwijany cel, Kanban, jakość kodu, raport z testów aplikacji, zużycie tokenów i koszt oraz zwijana historia sprintów. Linki `127.0.0.1` na VPS wymagają przekierowania również portów aplikacji.
- **Kanban:** To Do → In Progress → Ready to Test → Testing → Closed. Niebieskie karty oznaczają zadania, czerwone — błędy. „Więcej” pokazuje zapisane kryteria, powiązania i zgłoszenia. Tablica odczytuje stan fabryki: Ready to Test oznacza przygotowanego kandydata w kontrolach hosta przed QA, Testing obejmuje QA, review i sprawdzenie integracji. Odrzucone próby trafiają do To Do, nie do Closed. Liczniki otwarte/wszystkie liczą karty (nie liczą drugi raz zgłoszenia przejętego przez rzeczywiste zadanie lub ticket); zgłoszenie zamknięte bez wykonania nie zwiększa liczników ukończonych.
- **Zgłoszenia właściciela** można zapisywać przyciskiem „Dodaj zgłoszenie” w trybie operatora. Do zadania lub błędu można dodać jeden zrzut PNG/JPEG do 2 MiB (plik lub Ctrl+V). Nowy błąd zleca automatyczną analizę. Zgłoszenie trafia do `docs/feedback.md`, a obraz do prywatnego `.factory/feedback-images/`. Przy kolejnym planowaniu obraz trafia do Architekta i, po powiązaniu, do agentów pracujących nad zadaniem. Wymaga to modelu obsługującego obrazy. Pomiń sekrety i dane, których nie chcesz przekazywać dostawcy modelu. Panel odróżnia oczekiwanie, decyzję Architekta i wykonanie.
- **Diagnostyka:** sekcja **Co blokuje projekt** pokazuje zapisany błąd zadania lub etapu, liczbę prób oraz powiązane zgłoszenia. W historii sprintu widać jego własny zapis błędu i wyjście nieudanych poleceń hosta, jeśli zostało zachowane. **Dziennik prób i odmów zakresu** pobiera na żądanie do 30 zdarzeń z ostatnich 8 MiB dziennika projektu; pokazuje m.in. pliki objęte odmową i jej przyczynę. Nie odtwarza brakujących danych ani nie udostępnia surowych promptów. Zapisy diagnostyczne mogą zawierać dane projektu — nie udostępniaj ich publicznie.
- **Agenty:** dziewięć ról, w tym Frontend Developer. Karta pokazuje konfigurację modelu, dostawcy i reasoning z `factory.json`, ostatni model z historii (oraz poziom sesji Pi, jeśli zapisany), dostępność definicji i zaobserwowane wywołania (projekt, sprint, zadanie, czas). Aktualizacja co 5 s, bez wywołań modeli. Panel koreluje zdarzenia z końcówki dziennika (do 2 MiB na zajęty projekt) i sprawdza blokadę projektu. To obserwacja, nie lista PID-ów: brak widocznej aktywności nie gwarantuje, że żaden agent nie pracuje. Stary wpis bez blokady nie jest liczony. Stan aplikacji jest osobny: panel sprawdza tożsamość supervisora, nie ponawia testów HTTP. Na Linuxie panel potwierdza również dokładny proces odłączonej sesji (PID, czas startu, prywatny bundle CLI i identyfikator sesji w `/proc`). Pozwala to obsłużyć różnice odczytu czasu startu między procesami. Zatrzymanie takiej sesji używa istniejącego żądania `stop.request`, bez zabijania procesów po PID.
- **Sterowanie (opcjonalne):** `create`, `start`, `start --retry-failed`, `launch`, `stop`, `quality`. Formularz **Nowy projekt** pozwala utworzyć projekt bez agentów albo od razu rozpocząć jego przebieg po wyraźnej zgodzie. Jeśli utworzenie się uda, ale start się nie powiedzie, projekt pozostaje na dysku. „Zatrzymaj aplikację” dotyczy supervisora gotowej aplikacji; nie anuluje przebiegu agentów. Operacje są niezależne od połączenia z przeglądarką; jedna równocześnie na projekt i maksymalnie dwie w panelu. Blokady fabryki nadal obowiązują również przy poleceniach spoza panelu. Zwykłe operacje panelu nie są automatycznie ponawiane. Wynik i kod wyjścia są widoczne w panelu, szczegóły w logach procesu API. Lista operacji jest trzymana w pamięci, bez wznowienia po restarcie panelu. Historia sprintów pozostaje na dysku fabryki.
- **Naprawa po wykryciu błędu podczas pracy Dev** wymaga skonfigurowanego CLI. Ustawienie panelu `FACTORY_AUTO_RUNTIME_REPAIR=1` włącza dla wszystkich projektów automatyczne uruchamianie agentów i wykonywanie kodu. Może generować koszty. Domyślnie naprawę można zlecić ręcznie przyciskiem **Wznów naprawę**.
- Co 10 sekund panel sprawdza zakończone projekty. Otwarte zgłoszenie LogAnalyst z dowodami z bieżącej sesji i przypisanym zadaniem lub wdrożeniem uruchamia zwykły sprint. Panel zatrzymuje tylko tę sesję Dev, czeka na zwolnienie blokady i zachowuje wybrane wersje Stage i Prod. Pojedynczy wpis w logu, stara sesja, ręcznie zatrzymany Dev i zablokowany sprint nie uruchamiają automatycznej naprawy.
- Panel zapisuje próbę w `.factory/runtime-repair.json` przed zatrzymaniem Dev. Dla tego samego zgłoszenia dopuszcza jedną próbę automatyczną również po restarcie panelu. Nowe zgłoszenie identycznego objawu czeka do godziny od poprzedniej próby. Operator może wcześniej wybrać **Wznów naprawę**. Jeśli sam sprint się zablokuje, obowiązują zwykłe zasady obsługi blokad i wznowienia.


## Lokalnie na Windows

Wymagania: Node 22.12+ (zalecane LTS), .NET 10 SDK/runtime i istniejąca fabryka. Zatrzymaj wcześniejsze API panelu w jego terminalu (`Ctrl+C`), jeśli zajmuje port `5097`. Nie trzeba zatrzymywać fabryki ani gotowych aplikacji. Launcher kompiluje frontend w osobnym katalogu tymczasowym, niezależnie od uruchomionego Vite. Następnie w `SoftwareFactory.v2` uruchom:

```powershell
.\control-panel\start-panel.cmd
```

Skrypt buduje panel i startuje go na **http://127.0.0.1:5097** ze sterowaniem projektami. Nie zamykaj terminala podczas pracy. Jeśli port musi pozostać zajęty, podaj `-Port 5098` i użyj adresu z terminala.

### Logowanie, rejestracja i odzyskiwanie dostępu

- Przy pierwszym uruchomieniu panel tworzy konto **`admin`**. W terminalu wypisuje **64-znakowe losowe hasło** (`Admin password`) i pierwszy **jednorazowy kod rejestracyjny** (`One-time registration code`). Zapisz hasło w menedżerze haseł; nie pojawi się ponownie po restarcie. Pierwsze uruchomienie lub odzyskiwanie wykonuj w prywatnym terminalu, nie w logowanej sesji.
- **Zarejestruj się** wymaga loginu, hasła o długości co najmniej 14 znaków i ważnego kodu. Jedno udane użycie zużywa kod. Konto operatora widzi wszystkie projekty i może nimi sterować, jeśli serwer ma skonfigurowane CLI. Nie ma osobnych dostępów per projekt. Nie wpisuje się już tokena operatora, ale decyzje takie jak uruchomienie kodu nadal wymagają wyraźnego potwierdzenia.
- **Ustawienia → Konta i rejestracja** to panel administratora: generowanie/odwołanie kodu oraz blokowanie i odblokowywanie operatorów. Nowy kod unieważnia poprzedni i pojawia się tylko w momencie wygenerowania. Blokada unieważnia sesje operatora; nie zatrzymuje już uruchomionych operacji. Hasło można zmienić w **Ustawienia → Moje konto**. Sesja obowiązuje do wylogowania, restartu panelu lub upływu 12 godzin.
- Konta i skrót kodu pozostają po restarcie w `factory/.secrets/panel-accounts.json`, poza danymi projektów. Nie edytuj pliku ręcznie i nie przekazuj go użytkownikom; ogranicz dostęp systemowy do konta hosta i rób chronione kopie. Hasła są przechowywane jako solone skróty PBKDF2, nie jako tekst. Stary `FACTORY_CONTROL_TOKEN` nie jest już potrzebny i nie daje dostępu do API.

Jeśli utracisz hasło `admin`, w prywatnym PowerShellu (w `SoftwareFactory.v2`) uruchom poniższe polecenie, dopasowując `operator-5097` do użytego portu. Wypisze nowe losowe hasło i unieważni stare hasło oraz wszystkie sesje tego konta. `--reset-invite` zamiast `--reset-admin-password` odnawia kod rejestracji bez logowania. Polecenia nie uruchamiają serwera.

```powershell
$env:FACTORY_ROOT = (Resolve-Path ./factory).Path
dotnet ./.artifacts/control-panel/operator-5097/FactoryControl.Api.dll --reset-admin-password
```

### Raporty jakości kodu

Po przebiegu z włączonym Code Quality Engine sekcja **Jakość kodu projektu** pokazuje zakres analizy, maksymalne metryki Roslyn, przekroczenia progów, diagnostykę kompilatora, zapisane dowody testów i wynik Snyk. Kliknij nagłówek sekcji, aby ją zwinąć lub rozwinąć; przyciski raportu i zgłoszeń pozostają dostępne. Po udanym skanie tabela Snyk pokazuje **Critical / High / Medium / Low** dla całego projektu oraz osobno dla każdego przeskanowanego manifestu. Wiersz całego projektu nie liczy ponownie tego samego zgłoszenia z kilku manifestów. Starszy czysty raport pokazuje zera dla całego projektu, ale wymaga odświeżenia skanu, aby pokazać manifesty. Błąd lub brak skanu nie jest zerem podatności. Historyczne testy nie są przedstawiane jako nowy przebieg. Obok linku do pełnego raportu przycisk **Zgłoś błąd** otwiera formularz, w którym operator może opisać oczekiwaną poprawkę. Po zapisie zgłoszenie trafia do kolumny **To Do** w Kanbanie, bez uruchamiania fabryki. W Kanbanie otwórz **Więcej** na karcie zakończonego zadania, żeby zobaczyć raport jego plików. **Odśwież analizę jakości** działa dla projektu z wolną blokadą, wymaga sesji operatora i zgody; nie uruchamia aplikacji ani testów.

### Architektura projektu

**Architektura projektu** to osobny panel pod **Jakością kodu projektu**. Fabryka sprawdza reguły na zintegrowanym kodzie po każdym sprincie, również przy `codeQuality.enabled=false`. Samo otwarcie panelu nie uruchamia agentów.

Architekt określa granice modułów i reguły w `plan.fitness` podczas planowania projektu. W starszym projekcie uzupełnia je przy planowaniu kolejnego sprintu. Aby zrobić to wcześniej, po zwolnieniu blokady projektu wybierz **Odśwież jakość i architekturę** przy włączonych `codeQuality.enabled` i `codeQuality.agentEnabled`. Odświeżenie może uruchomić płatnych agentów Architect i CodeQuality oraz skonfigurowane skany Snyk. Do czasu przygotowania reguł projektu obowiązują doradcze reguły bazowe.

| Widok | Na co zwrócić uwagę |
|---|---|
| **Fitness functions** | Filtruj błędy, ostrzeżenia i brakujące pomiary. Rozwiń regułę, aby porównać wymaganie z wynikiem i historią. Nowe naruszenie oznacza, że poprzednio spełniona reguła zgłasza błąd lub ostrzeżenie. |
| **Moduły** | Wybierz moduł w tabeli lub na wykresie Main Sequence. Sprawdź zależności przychodzące i wychodzące, niestabilność, spójność i cykle. Abstrakcyjność i odległość od linii równowagi dotyczą modułów C#. |
| **Macierz DSM** | Moduł w wierszu korzysta z modułu w kolumnie. Kliknij liczbę połączeń, aby zobaczyć przykład w kodzie. Wykrzyknik oznacza zależność od mniej stabilnego modułu. |
| **Ewolucja** | Przejrzyj liczbę dodanych i usuniętych linii, często zmieniane pliki oraz moduły zmieniane razem. Analiza obejmuje do 100 zaakceptowanych zadań ze zmianami kodu produkcyjnego C# lub JS/TS w `src/`. Przy starszych zadaniach może brakować danych o liniach. |
| **Klasy i pliki** | Efferent Coupling (Ce, fan-out) liczy różne klasy lub pliki, z których korzysta dany element. Afferent Coupling (Ca, fan-in) liczy te, które z niego korzystają. Uwzględniamy bezpośrednie zależności klas C# oraz statyczne importy względne i reeksporty JS/TS. Do trendu trafiają tylko pełne pomiary. |

Najedź na nazwę metryki lub ikonę ⓘ, przejdź do niej tabulatorem albo dotknij jej na telefonie. Dymek objaśnia sposób liczenia wyniku. Zamkniesz go klawiszem Esc lub dotknięciem poza podpowiedzią.

**Ocena architektury** to procent spełnionych reguł wśród zmierzonych. Sprawdź też pokrycie pomiarem. `NOT MEASURED` oznacza brak podstaw do oceny i nie podnosi wyniku. `WARNING` jest zaleceniem. `FAIL` dla reguły `error` blokuje wdrożenie. Zmiana zestawu reguł rozpoczyna nową serię ocen, obejmującą do 30 pomiarów.

**Otwórz specyfikację reguł** prowadzi do `docs/architecture/fitness-functions.md`, a **Raport architektury** do `docs/quality/fitness.md`. [Przykład konfiguracji i lista reguł](../README.md#project-fitness-functions) pokazują też, jak test ma przekazać wynik. Przykładowo udana weryfikacja zintegrowanego kodu może wypisać w osobnym wierszu `SF_FITNESS FF-03 245.7` dla czasu P95 w milisekundach. Ręczne odświeżenie nie uruchamia testów.

### Raport z testów aplikacji

W szczegółach projektu osobna, zwijana sekcja **Raport z testów aplikacji** pokazuje liczbę wykonanych, zaliczonych, niezaliczonych i pominiętych testów oraz bieżącą liczbę zgłoszonych i otwartych błędów w Kanbanie całego projektu. Błędy w Kanbanie to zgłoszenia, nie kopia licznika niezaliczonych testów. Raport pokazuje ostatnią zapisaną weryfikację końcową z datą i sprintem. Jeśli jej nie ma, pokazuje odrębnie oznaczoną weryfikację zadań. Sumuje rozpoznane podsumowania z ostatniego uruchomienia każdego polecenia, bez doliczania ponowień ani prób uruchomienia usług. Przy braku liczników pokazuje „—”, nie zero. Otwarcie raportu nie uruchamia testów.

### Zużycie tokenów i koszt

W sekcji **Czas pracy** czas projektu biegnie od pierwszego rozpoczęcia zadania do ostatniego zakończenia lub zatrzymania. Podczas pracy licznik aktualizuje się co sekundę. Suma sesji obejmuje zapisane próby, również nieudane. Łączny czas zadań uwzględnia dodatkowo przerwy między próbami w ramach każdego zadania. Czasy równoległych zadań sumują się niezależnie. Powiązane zgłoszenia błędów nie doliczają drugi raz czasu zadania.

**Historia sesji** pokazuje zadanie, początek, koniec i czas każdej sesji, od najnowszej. Starsze próby są odtwarzane z dziennika. Gdy brakuje dat, panel oznacza niepełne dane i pomija próby bez pomiaru.

Tabela **Projekty** pokazuje tokeny i koszt wg Pi dla każdego projektu oraz liczniki **zadania / błędy / sprinty**. Zadania z planu i historii liczą się raz na identyfikator, błędy obejmują wszystkie pozycje w rejestrze (także rozwiązane), a sprinty wszystkie zapisane przebiegi. Nowe zgłoszenie ze skrzynki nie zwiększa tych liczników, dopóki nie trafi do planu lub rejestru.

W szczegółach projektu sekcja **Zużycie tokenów i koszt projektu** pokazuje sumę tokenów i koszt w USD według Pi. Po rozwinięciu widać wejście, wyjście, odczyt z cache i zapis do cache. Na kartach Kanbana widać sumę dla zadania, a po kliknięciu **Więcej** — to samo rozbicie. Liczniki obejmują wszystkie zapisane próby dla danego identyfikatora zadania. Planowanie, przygotowanie uruchomienia i inne koszty bez przypisania do zadania z bieżącej tablicy są wliczone do sumy projektu i pokazane osobno.

Panel korzysta z lokalnego `events.jsonl`: bierze nowe rekordy użycia lub odczytuje kwoty z zapisanych starszych odpowiedzi Pi. Nie dolicza surowej kopii odpowiedzi drugi raz i nie przelicza historii po dzisiejszych stawkach. Brak kwoty to nie zero; jeśli tylko część wpisów ma liczniki lub ceny, panel to zaznacza. Pi może podać cenę dostawcy albo wycenę według stawek modelu; nie jest to faktura, koszt abonamentu ani całkowity koszt infrastruktury. Odczyt nie wywołuje modeli.

### Modele agentów

Administrator może otworzyć **Ustawienia → Modele agentów** lub użyć linku **Ustawienia modeli** w widoku **Agenty**. Wybierz ustawienia domyślne fabryki albo rolę, wpisz identyfikatory dostawcy i modelu oraz wybierz poziom rozumowania. Puste pola roli i opcja **Dziedzicz** przywracają wartości domyślne fabryki. Zapis trafia do `factory.json` i obowiązuje od kolejnego uruchomienia procesu fabryki.

### Ustawienia Snyk dla całej fabryki

1. Zaloguj się jako administrator i otwórz **Ustawienia → Snyk**.
2. Podaj token Snyk. Możesz zapisać, zastąpić lub usunąć własny zapis fabryki. Panel nie wyświetla zapisanej wartości, a zapis nie kontaktuje się z Snyk ani nie uruchamia agentów.
3. Wróć do projektu i odśwież analizę. Jeśli proces ma własną zmienną `SNYK_TOKEN`, ma ona pierwszeństwo; w przeciwnym razie używany jest zapis panelu albo istniejąca sesja `snyk auth`.

Zapis nie trafia do `factory.json` ani projektu. Na Windows przechowuje go DPAPI dla bieżącego konta, więc panel i CLI powinny działać jako ten sam użytkownik. Na systemach Unix plik w `<FACTORY_ROOT>/.secrets/` chronią uprawnienia `0600` (katalog `0700`), bez szyfrowania pliku. Nie udostępniaj tego katalogu, nie umieszczaj go w repozytorium ani w zwykłych kopiach projektów. Używaj panelu lokalnie lub przez zaufany tunel SSH.

### Usuwanie projektu

Administrator może wybrać **Sterowanie → Usuń projekt** w widoku projektu, gdy sterowanie jest włączone. Najpierw zatrzymaj Dev, Stage i Prod i poczekaj na zakończenie sprintu oraz pozostałych operacji. Wpisz dokładny identyfikator projektu z zachowaniem wielkości liter. Gdy dane projektu zmienią się w trakcie potwierdzania, otwórz okno ponownie.

Operacja trwale usuwa lokalny kod, historię, pliki Dev, Stage i Prod oraz kopie robocze agentów. Pozostawia zewnętrzne repozytoria, usługi i wolumeny baz. Dane dostępowe PostgreSQL trafiają do prywatnego archiwum w `factory/.secrets/postgres/deleted/`. Dla nowej bazy użyj innego identyfikatora projektu. Jeśli po usunięciu pozostaną pliki, sprawdź w logach panelu ścieżkę katalogu `factory/.deleting-*`.

### Odzyskiwanie miejsca po próbach

W szczegółach projektu wybierz **Sterowanie → Wyczyść stare próby**. Podgląd pokazuje liczbę kopii do usunięcia i ich szacowany rozmiar plików (nie gwarantowaną zmianę wolnego miejsca). Sprzątanie nie następuje automatycznie: jako zalogowany operator potwierdź trwałe usunięcie, jeśli nie potrzebujesz już tych kopii.

Panel usuwa wyłącznie rozpoznane niepotrzebne katalogi prób z `factory/workspaces/<projekt>/` razem z ich plikami `*.baseline.json`. Zachowuje checkpointy i najnowsze próby nieukończonej pracy, w tym przygotowanie wdrożenia. Nie usuwa `factory/projects/<projekt>/`, raportów, historii sprintów, logów projektu ani danych aplikacji poza usuwanymi kopiami roboczymi. Nieznane kopie i katalogi bez pliku bazowego nie są usuwane. Operacja wymaga wolnej blokady projektu: nie działa podczas pracy fabryki ani działającej sesji supervisora. Jeśli pozostał zapis przerwanej integracji, najpierw wznów fabrykę, aby mogła odzyskać stan. Sprzątanie nie uruchamia agentów.

### Rozszerzenie zakresu zablokowanej poprawki

Bieżąca fabryka sama kieruje uzasadnione wnioski o istniejące pliki `src/`, `tests/` i `docs/` do Architekta. Poniższa zgoda operatorska pozostaje dostępna dla kwalifikujących się odmów zapisanych przez starszą wersję fabryki.

1. Otwórz zablokowany projekt w **trybie operatora**. W sekcji **Co blokuje projekt**, pod właściwym zadaniem, kliknij **Sprawdź rozszerzenie zakresu**.
2. Sprawdź identyfikator zadania, otwarte zgłoszenie, nazwę pliku i uzasadnienie z dziennika. Zaznacz zgodę na ten plik i kliknij **Zatwierdź plik**.
3. Po komunikacie o zapisaniu zgody wybierz **Wznów po błędzie**. Zatwierdzenie zakresu jest osobną operacją i nie uruchamia agentów. Status pozostaje zablokowany, dopóki normalna próba nie przejdzie weryfikacji, QA i Reviewera. W dzienniku sprintu widać zgodę operatora; w szczegółach blokady widać plik dodany do zakresu.

Funkcja nie jest edytorem planu. Działa tylko dla najnowszej automatycznej odmowy dotyczącej **jednego istniejącego pliku `.spec.ts` pod `tests/browser/`** wskazanego we wniosku powiązanym z otwartym bugiem. Panel sprawdza blokadę projektu, checkpoint, niezmieniony plik i zależności planu. Nie zatwierdza odmowy Architekta, nie przyjmuje dowolnej ścieżki, nie zmienia testu ani poleceń weryfikacji. Używa tego samego limitu trzech dodatkowych plików na zadanie co fabryka. Gdy podgląd odmawia, sprawdź jego komunikat — ponowne klikanie „Wznów po błędzie” nie dodaje dostępu.

### Tryb developerski (Vite i osobne API)

W PowerShell, w `SoftwareFactory.v2`:

```powershell
npm --prefix control-panel/web ci
$env:FACTORY_ROOT = (Resolve-Path ./factory).Path
# Bez CLI dostęp do projektów wymaga logowania, ale jest tylko do odczytu.
# $env:FACTORY_CLI_DLL = (node ./factory/cli-bootstrap.mjs).Trim()
dotnet run --project control-panel/Api/FactoryControl.Api.csproj --artifacts-path .artifacts/control-panel
```

W drugim terminalu (`SoftwareFactory.v2`):

```powershell
npm --prefix control-panel/web run dev
```

Otwórz **http://127.0.0.1:5187**. API słucha na **127.0.0.1:5097**. Jeżeli trzeba zmienić port API, ustaw `FACTORY_PANEL_PORT` w obu terminalach przed uruchomieniem. Aby wyłączyć sterowanie projektami, usuń `FACTORY_CLI_DLL` ze środowiska serwera i uruchom API ponownie.

## Ubuntu VPS: systemd + tunel SSH

Panel i fabryka powinny działać na tym samym hoście i na lokalnym systemie plików. **Nie wystawiaj publicznie ani panelu, ani API**, również po włączeniu logowania. Zalecana konfiguracja to dedykowany VPS i użytkownik `factory` bez `sudo`, dostęp dla operatora przez SSH. Konta operatorów mają dostęp do wszystkich projektów i mogą uruchomić fabrykę, która wykonuje kod, korzysta z sieci i może zużywać płatne tokeny. To narzędzie dla zaufanych operatorów, nie sandbox ani środowisko z izolacją użytkowników. Nie trzymaj na tym hoście niepowiązanych sekretów. Dostęp do standardowego socketu Docker zwykle daje praktycznie uprawnienia roota; skonfiguruj go tylko jeśli potrzebny, świadomie i na odizolowanym hoście.

1. Zainstaluj .NET 10 SDK z runtime ASP.NET Core, Node LTS (22.12+) i wymagania samej fabryki (Pi, poświadczenia modelu użytkownika `factory`, zależności projektów i opcjonalnie Docker; `setsid` z `util-linux`). Załóż użytkownika z katalogiem domowym, np. `sudo adduser --disabled-password factory`. Rozmieść istniejącą fabrykę pod `/opt/softwarefactory/SoftwareFactory.v2`; użytkownik `factory` potrzebuje zapisu do jej danych i `.artifacts/`. Zweryfikuj ścieżki w `factory.json` po migracji, szczególnie ewentualne ścieżki z Windows. Nie przenoś żywych PID-ów/sesji jako działających usług.
2. Zbuduj panel i przygotuj istniejące CLI jako użytkownik `factory`:

   ```bash
   cd /opt/softwarefactory/SoftwareFactory.v2
   npm --prefix control-panel/web ci
   npm --prefix control-panel/web run build
   dotnet publish control-panel/Api/FactoryControl.Api.csproj -c Release \
     --artifacts-path .artifacts/control-panel -o .artifacts/control-panel/panel
   node factory/cli-bootstrap.mjs      # skopiuj wypisaną ścieżkę DLL do FACTORY_CLI_DLL
   ```

   Jako administrator, po buildzie skopiuj zawartość `.artifacts/control-panel/panel/` do `/opt/softwarefactory/panel/`. `wwwroot/` musi znaleźć się razem z DLL. Node/Vite nie jest potrzebny do serwowania panelu; Node nadal jest używany przez samą fabrykę. Po aktualizacji źródeł fabryki przygotuj ponownie CLI i zmień ścieżkę na aktualny bundle. Panel sam nie rekompiluje CLI w trakcie operacji.
3. Utwórz `/etc/softwarefactory-panel.env` (właściciel `root`, tryb `0600`). Przykład:

   ```ini
   FACTORY_ROOT=/opt/softwarefactory/SoftwareFactory.v2/factory
   FACTORY_PUBLIC_ORIGIN=https://factory.example.com  # publiczny origin aplikacji, bez /app i końcowej ścieżki
   FACTORY_QA_FIXTURE_ORIGIN=https://qa-fixtures.example.com
   FACTORY_PANEL_PORT=5097
   # Opcjonalne; bez CLI projekty dostępne tylko do odczytu po zalogowaniu.
   # FACTORY_CLI_DLL=/opt/softwarefactory/SoftwareFactory.v2/.artifacts/factory-cli/<hash>/SoftwareFactory.Cli.dll
   ```

   Jeśli włączasz operacje, ustaw poprawną ścieżkę `FACTORY_CLI_DLL`. Sprawdź, czy `dotnet`, `node`, `pi` są dostępne pod ścieżkami użytkownika usługi. Jeżeli instalacja używa innych ścieżek lub innego HOME, dopasuj `ExecStart`, `PATH`, `HOME` w pliku usługi. Poświadczenia Pi skonfiguruj dla `factory`, a nie dla `root`.

   Dla podglądów QA z testowym CSV skonfiguruj osobny host DNS z TLS, np. `qa-fixtures.example.com`. Skieruj go przez HTTPS do publicznego routera na `127.0.0.1:5098`, zachowując nagłówek `Host`, i dodaj tę samą wartość `FACTORY_QA_FIXTURE_ORIGIN` w konfiguracji usługi `softwarefactory-public-router`. Router obsługuje pod tym hostem tylko syntetyczny CSV aktywnej sesji QA i zwraca CORS dla adresu podglądu dev.
4. Przed pierwszym uruchomieniem usługi utwórz konta w prywatnym terminalu, żeby hasło i pierwszy kod nie trafiły do journald:

   ```bash
   sudo -u factory env FACTORY_ROOT=/opt/softwarefactory/SoftwareFactory.v2/factory \
     dotnet /opt/softwarefactory/panel/FactoryControl.Api.dll --initialize-accounts
   ```

   Następnie z katalogu `SoftwareFactory.v2` jako administrator:

   ```bash
   sudo install -m 0644 control-panel/deploy/softwarefactory-panel.service /etc/systemd/system/
   sudo systemctl daemon-reload
   sudo systemctl enable --now softwarefactory-panel
   curl --fail http://127.0.0.1:5097/api/health
   sudo journalctl -u softwarefactory-panel -f
   ```

5. Z komputera operatora (`operator` to konto SSH na VPS):

   ```bash
   ssh -N -L 127.0.0.1:5097:127.0.0.1:5097 operator@twoj-vps
   ```

   Otwórz **http://127.0.0.1:5097** lokalnie. Gdy port klienta jest zajęty, zmień pierwszy `5097` (port lokalny), np. na `15097`.

Przed aktualizacją serwera poczekaj na zakończenie sprintów i zatrzymaj aplikacje poleceniem `stop`. Usługa systemd zatrzymuje całą swoją grupę procesów, również supervisory aplikacji wystartowane z panelu. Nie oznacza to automatycznego uporządkowania wszystkich zewnętrznych zasobów, np. Dockera, po wymuszonym zatrzymaniu. Operacje i aplikacje nie wznawiają się samoczynnie. Zachowuj kopię `factory/projects`, konfiguracji oraz potrzebnych workspace’ów przed migracją.

## API i weryfikacja

| Metoda | Ścieżka | Wynik |
|---|---|---|
| GET | `/api/health` | Gotowość procesu API (bez logowania) |
| GET | `/api/auth/session` | Konto bieżącej sesji lub `null` |
| POST | `/api/auth/login`, `/api/auth/register` | `username` i `password`; rejestracja wymaga też `invite`; zwraca sesję w ciasteczku |
| POST | `/api/auth/logout`, `/api/auth/password` | Wylogowanie lub zmiana hasła (`oldPassword`, `newPassword`) |
| GET | `/api/admin/accounts` | Lista kont i status kodu (tylko admin) |
| POST | `/api/admin/invite`, `/api/admin/invite/revoke` | Obrót lub unieważnienie kodu (tylko admin) |
| POST | `/api/admin/accounts/{username}/status` | Zmiana dostępu operatora (`enabled`, tylko admin) |
| GET | `/api/admin/projects/{nazwa}/delete` | Podgląd usunięcia i bieżąca wartość `revision` (tylko admin) |
| POST | `/api/admin/projects/{nazwa}/delete` | `{ "confirmation": "dokładny-identyfikator-projektu", "revision": "wartość-z-podglądu" }` — trwałe usunięcie projektu (tylko admin) |
| GET | `/api/overview` | Projekty, role, aktywność i ostatnie operacje |
| GET | `/api/projects/{nazwa}` | Szczegóły projektu, blokady, powiązane zgłoszenia i wszystkie sprinty |
| GET | `/api/projects/{nazwa}/sprints/{sprintId}/diagnostics` | Zapisane błędy prób, odmowy i zgody operatora dla sprintu |
| GET | `/api/projects/{nazwa}/tasks/{taskId}/scope-review` | Podgląd ostatniej odmowy, którą operator może zatwierdzić |
| POST | `/api/projects/{nazwa}/tasks/{taskId}/scope-review` | `{ "requestId": "identyfikator-z-podglądu", "confirmScope": true }` — zapis zgody dla dokładnego pliku bez uruchamiania |
| POST | `/api/projects` | `{ "name": "moj-projekt", "goal": "Opis celu" }`; opcjonalnie `"startAfterCreate": true` oraz `"confirmExecution": true` |
| POST | `/api/projects/{nazwa}/actions` | `{ "action": "start", "confirmExecution": true }` (`start`, `retry`, `launch`, `stop`) |
| GET | `/api/projects/{nazwa}/workspaces/cleanup` | Podgląd starych prób dla projektu (tryb operatora) |
| POST | `/api/projects/{nazwa}/workspaces/cleanup` | `{ "previewId": "identyfikator-z-podglądu", "confirmDelete": true }` — usuwa potwierdzone próby, nie uruchamia fabryki |
| POST | `/api/projects/{nazwa}/feedback` | Pola `kind` (`task` lub `bug`), `title`, `description`. Opcjonalnie `screenshot: {mimeType, data}` (base64) wraz z `confirmImageSharing: true`. Zwraca `201` po zapisie. Dla `bug` zleca automatyczny start asynchronicznie. |

Dostęp do danych i operacji wymaga ciasteczka sesji (`HttpOnly`, `SameSite=Strict`). Każdy POST wymaga `Content-Type: application/json` i nagłówka `X-Factory-Request: 1`. `start`, `retry`, `launch`, `quality` oraz `startAfterCreate: true` wymagają `confirmExecution: true`. `202` oznacza przyjęcie operacji, nie jej sukces; wynik sprawdzisz w `jobs` na `/api/overview` po ID. Nie ma endpointu do wykonywania dowolnych komend, edycji plików lub odczytu surowych promptów.

Po `npm ci`, `npm run build` dla `control-panel/web` i publikacji API jak wyżej, `npm --prefix control-panel/web run smoke` sprawdza API oraz rzeczywiste CLI na tymczasowej fabryce z atrapą Pi (bez modeli i bez zmian istniejących projektów). Aby dołączyć nawigację przeglądarkową na desktopie i telefonie, zainstaluj Chromium (`npx playwright install chromium` z `control-panel/web`) i uruchom testy z `PANEL_TEST_BROWSER=1`. Możesz wskazać istniejącą przeglądarkę przez `PANEL_TEST_CHROMIUM`. Domyślnie testy szukają opublikowanego API w `.artifacts/control-panel/panel`; nadpisanie: `PANEL_TEST_API_DLL`.
