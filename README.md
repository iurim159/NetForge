# NetForge

Tool a riga di comando (.NET 10) per gestire gli **utenti locali** su tante macchine **Windows** e **Linux** insieme, partendo da un file CSV.

Da un unico menu, su tutte le macchine contemporaneamente, puoi:

- verificare se un utente esiste;
- creare utenti (normali o amministratori) dove mancano;
- cambiare la password di un utente;
- eliminare un utente.

Sostituisce il collegarsi via RDP o SSH a ogni macchina per fare `net user` o `useradd` una per una.

## Caratteristiche

- **Standalone**: un unico `netforge.exe` con il runtime .NET incluso. Non si installa nulla e non scarica nulla quando gira.
- **Agentless**: sulle macchine di destinazione non viene copiato né installato nulla.
  - **Windows** (porta 445, SMB): usa le API di rete di Windows per gli utenti (protocollo SAMR su `\\host\IPC$`). Nessun servizio stile PsExec.
  - **Linux** (porta 22, SSH): esegue solo comandi remoti (`useradd`, `chpasswd`, `usermod`, `userdel`).
- **Riconosce da solo il sistema operativo**, se la colonna OS del CSV è vuota.
- **Verifica le credenziali prima di tutto** e lavora solo sulle macchine dove funzionano.
- **Sempre attivo**: gira in un menu e non si chiude mai da solo.
- **Esiti solo a video**: nessun file di report.

## Requisiti

- Il tool gira su **Windows** (x64), perché per parlare con le macchine Windows usa le API di rete di Windows.
- Macchine Windows di destinazione raggiungibili sulla porta **445**.
- Macchine Linux di destinazione raggiungibili via **SSH** sulla porta **22**.

## Build

Serve l'SDK .NET 10.

```bash
dotnet publish src/NetForge -c Release -o dist
```

Il risultato è `dist/netforge.exe`: win-x64, self-contained, file singolo (circa 40 MB). Si può copiare e usare su qualsiasi PC Windows x64 senza installare niente.

Per una build di sviluppo:

```bash
dotnet build src/NetForge
```

## Avvio

```bash
netforge                                   # usa hosts.csv nella cartella corrente
netforge --csv C:\percorso\hosts.csv       # oppure trascina il CSV sull'exe
netforge --csv hosts.csv --parallel 20 --timeout 5
```

| Opzione | Descrizione | Default |
|---|---|---|
| `--csv <file>` | CSV degli host da caricare all'avvio | `hosts.csv` |
| `--parallel <n>` | numero di host elaborati in parallelo | 10 |
| `--timeout <s>` | timeout di connessione in secondi | 10 |

Se il CSV indicato non esiste, NetForge chiede il percorso all'avvio.

## CSV degli host

Contiene le macchine su cui lavorare e le credenziali admin di ognuna.

```
ip;user;password;os
192.168.1.10;Administrator;PasswordAdmin1;windows
192.168.1.20;root;PasswordRoot;linux
192.168.1.21;ubuntu;PasswordSudo;linux
192.168.1.30;admin;Password;
```

Vedi [hosts.example.csv](hosts.example.csv).

- Separatore `,` o `;`, rilevato da solo. L'intestazione è facoltativa e le righe che iniziano con `#` vengono ignorate.
- **Colonna `os`**: `windows`, `linux`, oppure vuota (o `auto`) per il rilevamento automatico.
- **Windows**: usa l'`Administrator` integrato oppure un admin di dominio (`DOMINIO\utente`). Vedi la nota sul Remote UAC più sotto.
- **Linux**: `root`, oppure un utente con sudo.

## Verifica credenziali

Appena il CSV viene caricato, prima di qualsiasi altra cosa, NetForge prova le credenziali su ogni host in parallelo.

- **Windows**: login SMB su `IPC$`, poi accesso alla share `ADMIN$` per confermare i diritti di amministratore. Questo controllo intercetta anche il Remote UAC.
- **Linux**: login SSH, poi verifica dei privilegi: root, sudo senza password, oppure sudo con la password del CSV (provata davvero con `sudo -k true`).
- **OS automatico**: gli host con OS vuoto vengono rilevati in questa fase. L'OS trovato viene memorizzato e non viene ricalcolato a ogni operazione.
- **Host irraggiungibili**: prima di collegarsi viene controllata la porta (445 o 22), così un host spento va in errore in circa 3 secondi.

Alla fine vedi un esito per host e un messaggio riassuntivo. Le operazioni sugli utenti vengono eseguite **solo sugli host con credenziali verificate**; gli altri restano esclusi, con un avviso.

## Menu

```
  1) Verifica se un utente esiste
  2) Crea utenti da CSV (user;password;admin)
  3) Cambia password utente
  4) Elimina utente
  5) Carica un altro CSV (con verifica credenziali)
  6) Ricarica CSV e riverifica credenziali
  7) Mostra host e stato credenziali
  0) Esci
```

- Non si chiude mai da solo: dopo ogni operazione, e anche dopo un errore, torna al menu. Si esce solo con `0` e conferma.
- `Ctrl+C` interrompe l'operazione in corso e riporta al menu.
- Per ogni host viene stampata una riga colorata con l'esito: `OK`, `CREATO`, `ESISTE`, `ASSENTE`, `PASSWORD`, `ELIMINATO` o `ERRORE`. Alla fine c'è un riepilogo con l'elenco degli host in errore.
- Le password vengono chieste senza mostrarle a video, con conferma.
- Se modifichi il CSV degli host, usa la voce 6 per ricaricarlo e riverificare le credenziali.

### 1) Verifica se un utente esiste

Chiede il nome utente e, su ogni host, indica se è presente e se è amministratore. Non modifica niente.

### 2) Crea utenti da CSV

La creazione si fa **solo da un secondo CSV**, quello degli utenti: non si possono inserire utenti a mano. Tutte e tre le colonne sono obbligatorie.

```
user;password;admin
mario;Password1!;si
luca;Password2!;no
```

Vedi [utenti.example.csv](utenti.example.csv).

- **Colonna `admin`**: `si`/`no`, ma anche `admin`/`user`, `1`/`0`, `true`/`false`. Se è vuota il file viene rifiutato: il ruolo va sempre indicato.
- Se la password contiene il separatore, va messa tra virgolette: `"Pass;word"`.
- **Controlli prima di toccare qualsiasi macchina**: basta un solo errore per rifiutare tutto il file. Ogni errore viene segnalato con il numero di riga. Errori possibili:
  - colonne mancanti o in eccesso;
  - password vuota;
  - valore `admin` non valido;
  - utente duplicato;
  - nome non valido per uno degli OS presenti.
- Prima di procedere viene mostrata un'anteprima: utente, tipo e password mascherata.
- Per ogni utente, su ogni host verificato, l'utente viene creato **solo dove non esiste già**. Dove esiste, non viene toccato.
- Alla fine c'è un riepilogo per utente (creato / esisteva / errori) con l'elenco degli errori.
- Il CSV utenti contiene password in chiaro: conservalo con cura e cancellalo dopo l'uso.

### 3) Cambia password utente

Chiede il nome utente e la nuova password, poi la imposta su ogni host dove l'utente esiste. Dove l'utente non esiste, l'esito è un errore.

### 4) Elimina utente

- Se l'utente non esiste su un host, l'esito è **ASSENTE**, non un errore.
- Va confermata **riscrivendo il nome dell'utente**: l'operazione è irreversibile.
- Su Linux puoi scegliere se eliminare anche la home directory.
- **Account protetti**: NetForge rifiuta sempre di eliminare:
  - l'account admin del CSV usato per collegarsi a quell'host;
  - gli account integrati di Windows (Administrator, Guest, DefaultAccount, WDAGUtilityAccount, krbtgt);
  - su Linux `root` e qualsiasi account di sistema con uid sotto `UID_MIN` (di solito 1000).
- Su Windows viene eliminato l'account, ma la cartella profilo `C:\Users\<utente>` resta sul disco: SAMR non la gestisce.

## Modalità test (`test.csv`)

Se il file degli host si chiama **`test.csv`** (in qualsiasi cartella, maiuscole o minuscole indifferenti), NetForge:

- **non legge il file**, che può anche non esistere;
- considera le credenziali valide, con **nessun host**;
- ti fa usare tutto il menu con tutti i controlli, per esempio la validazione del CSV utenti, l'anteprima e le conferme;
- alla fine di ogni operazione scrive `MODALITÀ TEST: ... nessuna macchina toccata`, senza collegarsi a niente.

```bash
netforge --csv test.csv
```

Per uscire dalla modalità test basta caricare un CSV host vero con la voce 5.

> Attenzione: un vero elenco di host salvato come `test.csv` verrebbe ignorato. Dagli un altro nome.

## Comportamento per OS

| | Windows (445) | Linux (22) |
|---|---|---|
| Verifica credenziali | login su `IPC$` + accesso a `ADMIN$` | login SSH + verifica root/sudo |
| Verifica utente | `NetUserGetInfo` | `id -u` |
| Crea utente | `NetUserAdd` (gruppo Users) | `useradd -m` (fallback `adduser -D` su BusyBox/Alpine) |
| Admin | gruppo Administrators, risolto dal SID `S-1-5-32-544` (funziona anche se il nome è localizzato, es. "Administratori") | gruppo `sudo` oppure `wheel` |
| Password | `NetUserSetInfo` livello 1003 | `chpasswd` (password via stdin, mai in riga di comando) |
| Elimina | `NetUserDel` (il profilo in `C:\Users` resta) | `userdel` (o `deluser`), home rimossa solo se richiesto |
| Privilegi richiesti | admin locale integrato o admin di dominio | root, sudo senza password o sudo con la password del CSV |

## Rilevamento automatico dell'OS

Quando la colonna `os` è vuota:

- solo la porta 445 aperta → **Windows**;
- solo la porta 22 aperta → **Linux**;
- entrambe aperte → legge il banner SSH: `OpenSSH_for_Windows` → **Windows**, altrimenti **Linux** (per esempio un Linux con Samba).

## Note e limiti

- **Remote UAC (Windows)**: un admin *locale* diverso dall'`Administrator` integrato riceve "accesso negato" via rete. Soluzioni:
  - usare l'`Administrator` integrato;
  - usare un admin di dominio (`DOMINIO\utente` nel CSV);
  - impostare `LocalAccountTokenFilterPolicy=1` sul target.
- **SSH**: la chiave host viene accettata senza controllo `known_hosts`. È pensato per una rete interna gestita.
- **sudo con `requiretty`**: non supportato. Va disabilitato, oppure si usa root.
- **Profili Windows**: eliminando un utente, la cartella `C:\Users\<utente>` resta sul disco.
- **Password nei CSV**: sia il CSV host sia il CSV utenti contengono password in chiaro. `hosts.csv` e `utenti.csv` sono nel `.gitignore`; non caricarli mai in un repository.

## Struttura del progetto

```
src/NetForge/
  Program.cs                  menu, flusso delle operazioni, modalità test
  Cli/ConsoleUi.cs            banner, output colorato, input e password
  Core/Models.cs              tipi di base (host, operazioni, esiti)
  Core/HostCsvReader.cs       lettura CSV host
  Core/UserCsvReader.cs       lettura CSV utenti
  Core/Validation.cs          validazione nomi, password, account protetti
  Core/BatchRunner.cs         esecuzione parallela sugli host
  Detection/OsDetector.cs     rilevamento OS e controllo porte
  Providers/WindowsSmbProvider.cs   Windows via SMB/SAMR
  Providers/LinuxSshProvider.cs     Linux via SSH
hosts.example.csv             esempio CSV host
utenti.example.csv            esempio CSV utenti
```

## Prossimi passi

- Togliere del tutto la colonna OS dal CSV degli host, affidandosi solo al rilevamento automatico.
