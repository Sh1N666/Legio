# Legio Scheduler — Instrukcja uruchomienia benchmarku (Praca magisterska)

## 1. Przed uruchomieniem (ważne dla wiarygodności wyników)

* **Laptopy:** podłącz zasilacz i ustaw plan zasilania na **Wysoka wydajność** (*High Performance* / *Performance*).
* Zamknij cięższe aplikacje w tle (gry, przeglądarkę z dużą liczbą kart, kompilatory, maszyny wirtualne, streamy).
* Podczas trwania testu (ok. 3–8 minut w zależności od procesora) nie korzystaj z komputera. Program automatycznie monitoruje obciążenie tła.

## 2. Uruchomienie — Windows (`win-x64`)

1. Wejdź do folderu `win-x64`.
2. Uruchom plik wykonywalny (`.exe`) dwuklikiem lub z poziomu terminala (PowerShell / CMD).
3. Jeśli pojawi się ostrzeżenie **Windows SmartScreen** (binarka jest niepodpisana), kliknij **Więcej informacji** → **Uruchom mimo to**.
4. Poczekaj na komunikat `[DONE]` w oknie konsoli.

## 3. Uruchomienie — Linux (`linux-x64`)

1. Otwórz terminal w folderze `linux-x64`.
2. Nadaj uprawnienia do uruchamiania (podstaw nazwę pliku wykonywalnego):
   ```bash
   chmod +x ./<nazwa_pliku>
   ```
3. Uruchom benchmark:
   ```bash
   ./<nazwa_pliku>
   ```
4. Poczekaj na komunikat `[DONE]` w terminalu.

## 4. Odesłanie wyników

Po zakończeniu testu w tym samym folderze zostaną wygenerowane dwa pliki:
* `legio-benchmark-*.log`
* `legio-benchmark-*.json`

Proszę o odesłanie **obu** plików. Dzięki za pomoc!
