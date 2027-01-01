# Kontrola dostępności formularza

Narzędzie uruchamia w osobnym kontenerze przeglądarkę Chromium z oknem, Orcę i syntezator eSpeak NG. Każdy test dostaje własny pulpit Xvfb, profil i lokalny serwer HTTP. Kontener działa bez sieci zewnętrznej, dostępu do plików hosta i urządzeń dźwiękowych. Dźwięk jest wyciszony. Wynik potwierdza tekst przekazany przez Orcę do Speech Dispatcher. Nie ocenia jakości nagrania ani zrozumiałości wymowy.

## Użycie przez QA

1. Sprawdź narzędzie poleceniem `/opt/softwarefactory/qa-accessibility/factory-a11y --self-test`. Ten test używa przykładowego formularza.
2. Zbuduj frontend z bieżącej próby. Sprawdź prefiks ścieżki w wygenerowanym pliku index.html. Przygotuj w swoim katalogu roboczym JSON ze scenariuszem na podstawie `example.json` i istniejącego testu regresji. Stosuj wyłącznie syntetyczne dane. Jeśli istnieje zgodny przykład w `/opt/softwarefactory/qa-accessibility/cases/<projekt>/<zadanie>.json`, skopiuj go do swojego katalogu roboczego i zweryfikuj zgodność z bieżącym interfejsem.
3. Uruchom `/opt/softwarefactory/qa-accessibility/factory-a11y --dist src/frontend/dist --case qa-input.json`. Oba argumenty wskazują ścieżki pod bieżącym katalogiem. Nie używaj linków symbolicznych ani plików prywatnych. Dla każdej próby użyj aktualnego buildu. Zachowaj wynik i skrót wejścia. Usuń własne tymczasowe dane scenariusza po sprawdzeniu.
4. Niezależnie wykonaj testy Playwright i kontrole hostowanego podglądu. Wynik formularza obejmuje wyłącznie wskazane pole, scenariusz i szerokość okna. Sprawdź także wzrokowo czytelność i widoczność treści. Brak dowodu blokuje akceptację.

`mount` to prefiks z ukośnikami, np. `/app/example/dev/` (domyślnie `/`). `start` podaje ścieżkę widoku względem prefiksu. `mock` zawiera odpowiedzi testowe dla metod i ścieżek bez prefiksu i parametrów, np. `{"GET /api/me":{"json":{"name":"QA"}},"PUT /api/config":{"status":400,"json":{"message":"Sprawdź dane"}}}`. Akcje `steps` to tablice z operacją i selektorem CSS. Dostępne są `wait`, `click`, `fill` oraz `select`. Dwie ostatnie wymagają trzeciego parametru z wartością. `focusLink` wskazuje odsyłacz w podsumowaniu błędów, `field` powiązane pole, a `announcement` oczekiwany komunikat.

Test powiększa stronę klawiszami przeglądarki do 200%, porównuje skalę i szerokość, sprawdza przepełnienie dokumentu, wiązanie aria-describedby, przejście fokusu po Enter i komunikat wysłany przez Orcę po aktywacji odsyłacza. Wynik FAIL wymaga zbadania. Nie skracaj oczekiwanego komunikatu w celu ominięcia błędu.

## Instalacja na hoście Linux z Dockerem

Zbuduj obraz w tym katalogu i zapisz jego pełny identyfikator w pliku `image.id` obok skryptu. Umieść katalog w /opt/softwarefactory/qa-accessibility jako pliki tylko do odczytu dla agentów, a skrypt oznacz jako wykonywalny. Użytkownik fabryki musi mieć dostęp do uruchomienia obrazu. Usługa korzysta tylko z lokalnego obrazu o wskazanym identyfikatorze. W razie braku instalacji zgłoś błąd infrastruktury.

```sh
docker build --pull -t factory-qa-a11y:local .
docker image inspect factory-qa-a11y:local --format '{{.Id}}' > image.id
chmod 755 factory-a11y
./factory-a11y --self-test
```
