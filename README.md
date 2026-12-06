# HostPinger

[![build](https://github.com/gr584/HostPinger/actions/workflows/build.yml/badge.svg)](https://github.com/gr584/HostPinger/actions/workflows/build.yml)

<!--
  The section between the two markers below is also the application's own About page: the file is
  embedded in the assembly and that section is rendered there, so this is the only copy of it.

  Two things to keep in mind when editing it. It has to stand on its own — a link to another
  heading in this README has nothing to point at once the section is rendered by itself — and the
  inline <span class="badge …"> elements are what draw the real status badges on that page. GitHub
  drops the class and shows the text, so both readings work.
-->
<!-- BEGIN: about -->

Pings a configured list of hosts on a schedule, records every attempt in a local SQLite database,
and serves a web UI over the history it builds up: what is reachable now, how fast it is
answering, and how long it was last unreachable.

It runs as a background service on Linux, packaged as an RPM for Fedora and a deb for Debian.

## The web UI

Every page carries a theme picker in the top right: **Auto** takes the light or dark setting from
the browser and follows it as it changes, **Light** and **Dark** pin it. The choice is remembered
by the browser that made it rather than by the service, so each machine viewing the same
HostPinger can be set differently.

Beside it, once a password has been set, is whether this browser is **Locked** or **Unlocked**, and
clicking it opens the overlay that changes that — see *Locking* below. Until one has been set it
reads **Set password** and leads to `/password`. While a backup or a restore is under way, from
any browser, it reads **Backup in progress** or **Restore in progress** instead: nothing can be
changed until that has ended. Everything described here can be read either way; the password only
decides who can change something.

### Hosts — `/`

The list of everything being monitored, one row per host, in name order until a heading is clicked,
updated within a second of anything changing. Clicking a row opens that host's ping graph, and
clicking its last downtime opens that graph on the outage itself.

- **Status** — <span class="badge text-bg-success">**Up**</span> when the last ping was answered, <span class="badge text-bg-warning">**Retrying**</span> once pings start going unanswered, <span class="badge text-bg-danger">**Down**</span> once it has used up the *Retry attempts* it is allowed, <span class="badge bg-body-secondary text-body-secondary">**Waiting…**</span> until the first round covers a newly added host, and <span class="badge text-bg-secondary">**Paused**</span> for a host that is not being pinged at all. Hovering **Retrying** says how many pings it has missed so far, and how many make it down.
- **Last ping** — the round trip in milliseconds, or *no reply*, with how long ago the attempt was
  made.
- **Last downtime** — when the host was last seen up before it stopped answering, and how long it
  stayed unanswered. An ongoing outage keeps counting. A run of missed pings the host recovered
  from inside its *Retry attempts* is not an outage and is not reported, so a host that is
  retrying goes on showing whatever outage it last had. Clicking the cell opens the graph on that
  outage. One that is over arrives paused, over a range twice as long as the outage with it in the
  middle, so a quarter of the chart either side of it is what led up to it and what came after.
  One that is still running arrives live instead, over a window one and a half times as long as
  the outage so far — the outage fills the last two thirds of the chart and what led up to it the
  first third — and the chart goes on following the clock from there, so the outage takes up more
  of it as it lasts and the recovery arrives on screen as it happens.
- **Sorting** — clicking a column heading orders the table by it, and clicking that heading again
  turns the order round. **Name** and **Address** read A to Z first; the three columns that say how
  a host is doing lead with the worst of what they show — down before up, no reply before a slow
  reply, the most recent outage first. Hosts with nothing in the column being sorted on stay at the
  end whichever way it is read, and hosts that tie fall back to their names. The order is kept in
  the address, so it survives opening a host's graph and coming back, and a table sorted to show
  what is wrong can be sent to someone as a link. Each browser also remembers the last order it
  chose, so the Hosts page opened from the menu, or anywhere without an order in its address,
  comes back sorted the same way.
- **Add, edit and delete** — a host is a name and an address, either an IP address or a name to
  resolve. Addresses are unique, and a delete asks for confirmation because it takes the host's
  recorded history with it. Offered only while the browser is unlocked, as below.
- **Pause and resume** — the toggle stops a host being pinged without deleting it, so its history
  survives planned maintenance.

### Graph — `/graph`

Round-trip time plotted against time, for up to eight hosts at once. It reloads every five seconds
and resizes with the window.

- **Time windows** — 15 minutes, 1 hour, 6 hours, 24 hours or 7 days. Long windows are averaged
  down to one point per pixel of plot width, so a week of history draws as quickly as a quarter of
  an hour of it, at whatever detail the display can actually show. Each point covers a fixed
  stretch of the clock rather than one measured back from now, so a refresh only fills in the point
  at the leading edge and drops the one that has fallen off the far end: the rest of the line keeps
  the shape it had and slides along.
- **Zoom to a period** — dragging across the plot redraws the chart over just the stretch of time
  the drag covered, and dragging back to where it started abandons it. Where the drag ends decides
  what it means: run it into the right-hand edge of a live chart and it picks a narrower window
  that still ends at *now*, so the chart goes on following the clock; stop short of the edge, or
  zoom in further on a period already picked out, and it is a fixed period out of the past.
- **Live and paused** — a bar above the chart gives the width of the range on screen and its
  exact times, such as *7 d: 28 Nov 17:17:37 → 5 Dec 17:17:37*, and adds *No ping data in this
  range* when none of the plotted hosts has a ping in it. The chart keeps its axes even then, so a
  move can carry on through an empty stretch. The top of the controls beside the chart says which
  of live and paused it is. A fixed period reads as
  <span class="badge text-bg-warning">**Paused**</span>, and the five-second refresh stops for as
  long as one is on screen, so it stays where it was put rather than being dragged back to the
  present. **Resume live**, beside it and greyed out while the chart is live, keeps the width of
  the range on screen and starts it following the clock again, so a two-hour period resumes as the
  last two hours. Picking a time window on a paused chart changes only its width, about the middle
  of the range on screen, as **Zoom out** does: the chart stays paused on that stretch of the past,
  and follows the clock again only when the new width brings it up to *now*. The button of the
  width on screen is lit whether the chart is live or paused.
- **Host picker** — every host by name, searchable by name or address. Where the search leaves a
  single match, Enter selects it and closes the picker.
- **Shareable selection** — the hosts on the chart are part of the URL, so a particular comparison
  can be bookmarked or sent to someone else.
- **Opening on a period or a window** — an address can name what to open on: `?from=…&to=…` in
  UTC arrives paused on that period, exactly as one zoomed into by hand would, and `?window=…` in
  seconds arrives live over a window that wide. That is how the Hosts page's *Last downtime*
  column opens the graph on a particular outage — paused on one that is over, live on one that is
  still running. Anything that cannot be read is passed over rather than argued with, and the
  chart opens live over its usual window.
- **Hover readout** — a crosshair with every plotted host's value at that moment, an unanswered
  ping reading as *down*.
- **Legend** — the latest value per host, and a click hides or shows a series, which also rescales
  the axis to what is left.
- **Gaps are drawn as gaps** — the line breaks at an unanswered ping and marks it with a cross
  along the baseline, rather than bridging the outage. It breaks the same way across a stretch
  where nothing was recorded at all, so a stopped service does not read as a flat, healthy line.
- **Stable colours** — each host keeps its colour as the selection changes, and as the picker is
  searched or another host is added, from a palette chosen to stay distinguishable with colour
  vision deficiency. A colour follows the host rather than its place in the list, which is why the
  picker is read in name order but coloured in the order the hosts were added.

### Resolver errors — `/resolver-errors`

The addresses that could not be turned into an IP address, one row each, updated as each round
lands, as the Hosts page is. A round that cannot resolve a host never asks it anything, so the
failure is recorded here rather than as a missed ping — a name that does not resolve is not the
same as a host that is down, and this is where the difference can be read without going through
the log.

- **One row per address**, the most recently failed at the top, however many rounds it has failed
  in. Every failure is stored; the row is what they add up to.
- **Reason** — <span class="badge text-bg-secondary">**Timed out**</span> when the lookup did not
  come back inside the *Resolve timeout*, which usually says more about the resolver than about
  the name, <span class="badge text-bg-warning">**No addresses**</span> when it came back with
  nothing in it, and <span class="badge text-bg-warning">**Lookup failed**</span> when it failed
  outright — an unknown name, or no resolver able to answer. What is shown is the most recent
  failure's reason, and hovering it explains what it means.
- **Last 24 h**, **Last 7 d** and **Last 30 d** — how many failures fall inside each window,
  counted back from now. They are what separate an address failing every round from one that
  failed once last week; an address whose failures have aged out of the narrower windows is still
  listed, with a dash in each of them.
- **Kept for 30 days** — failures older than that are deleted on the next ping round, so the
  widest column is the whole of what is stored and an address stops being listed once its last
  failure has aged out. This happens whatever the maximum database size is set to: it is about
  there being nothing left to read rather than about disk space.
- **The address rather than the host** — the rows belong to the address that was looked up, so
  they survive a host being re-pointed or deleted. The host's name is shown beside it for as long
  as one still carries that address.

### Configuration — `/configuration`

The settings that can be changed while the service is running. Saving writes them to a table in
the database and they take effect from the next ping round — no restart, and nothing to edit on
disk. The table only holds what has been saved here; everything else keeps falling through to
`appsettings.json` and the environment. They can be read whether or not the browser is unlocked,
and saved only when it is.

- **Ping interval** — how often every enabled host is pinged. Default 30 seconds.
- **Timeout** — how long to wait for a reply before recording the host as down. Default 5 seconds.
- **Resolve timeout** — how long to wait for a host name to become an address. Default 3 seconds.
  Separate from the reply timeout, which does not cover resolution, so a name that hangs cannot
  set the pace of the round on its own. A name that does not resolve in time is skipped for that
  round rather than recorded as down, and the failure is listed on the *Resolver errors* page.
- **Retry attempts** — how many times a host that misses a ping is retried before it counts as
  down. Default 3, and never less than 0. A host reads as *Retrying* rather than *Down* while it
  has attempts left, and a run of misses it recovers from inside them is not reported as downtime
  at all, so a dropped packet or a moment of congestion does not read as an outage; 0 allows no
  retries and makes the first missed ping count, as it did before this setting existed. It
  changes what is reported rather than what is recorded — every attempt is stored either way, and
  changing it re-reads the whole history rather than only applying from here on.
- **Maximum database size** — the oldest recorded history is pruned once the file grows past this.
  Default 1024 MB. It can be at most half of what the database's files and the free space on their
  disk come to, less 64 MB, so that a backup's copy, which is written beside the database, always
  fits: the page shows that figure under the box and refuses a larger one. Half of the database's
  own room rather than of the disk, since the disk is usually shared with the operating system and
  everything else. If something else fills the disk later, the page says the limit in force is more
  than is safe, and nothing is pruned for it: pruning to make room would hand the history's space to
  whatever is filling the disk. Once less than 64 MB is free, the database stops growing instead.
  Each round makes room for what it records by deleting the oldest history, and writes into the
  space that leaves inside the file, where nothing else can take it, so monitoring carries on with
  the history there is. That history settles a little shorter at first, by about a fifth in the
  tests, as the indexes fill to how they stay under turnover, and holds steady from there. The
  Configuration page says so while it lasts, with what the disk has free, and the log says when it
  starts and when it ends. The database grows again, up to its limit, once the disk has room. A disk
  with nothing free at all can still fail a round, since SQLite needs a little room for its
  write-ahead log. 0, which used to turn pruning off, is refused, and a 0 already set is replaced at
  the next start by the safe limit, or by the database's own size where that is more, so the upgrade
  itself deletes nothing. A limit lowered below the file is worked down a slice a round, each round
  pruning for at most a quarter of the interval, so monitoring carries on meanwhile; on the
  benchmarks' database that comes to about 2.5 MB a second of pruning.
- **Capacity estimate** — the current file size, how fast it is growing at the present host count
  and interval, and roughly how much history fits inside the limit at that rate. While the disk is
  nearly full it says the file is held at its size instead, and how much history that size holds.
- **Backup** — downloads a snapshot of the whole database: hosts, history, settings and the hashed
  password, if one is set, all travel with it. The copy is consistent, of the moment it began,
  while monitoring carries on, and compacted, so it weighs what the data weighs rather than what
  the file on disk does. It is written beside the database before the download starts, so the disk
  needs room for it there. Unlock to use it; with a password set, it asks for the current one
  first, in an overlay like the one that unlocks. The overlay shows how far the snapshot has got,
  and the download starts once it is written; Cancel or Escape stops it partway. From the button
  until the snapshot is written, no browser can change anything; see *One at a time* below. The
  download itself is outside that, and every browser is as it was.
- **Restore** — uploads a backup and replaces the current database with it. The overlay says so
  before the file is chosen, and choosing it starts the restore, with no confirmation after that.
  The file is checked before anything is replaced: it must be an intact SQLite database with
  HostPinger's schema and no triggers or views, which HostPinger never creates, and one from a newer
  version is refused. Everything comes from the backup, including its password or the lack of one,
  so a backup that has one then asks for it in a step of its own, and is only restored with it:
  whoever restores it can unlock afterwards, and has to. A restore that brings a password leaves
  every browser locked, the one it was restored from included, until each is unlocked with that
  password, even where it is the very password that was set before. A wrong password can be tried
  again without sending the file again, since the upload waits beside the database. Cancel or
  Escape leaves instead, which deletes the upload and replaces nothing, and so does leaving the
  step for five minutes, however many answers were tried in them. A backup that
  never stored a password leaves the one configured in `appsettings.json` or the environment in
  force, if there is one, and asks for that instead; a backup without a password asks for nothing,
  goes straight in once it has passed, and unlocks the service. A backup from an older version is
  migrated up where it lies, once the password is given, the way an old database is at startup,
  while monitoring carries on; that needs room beside the database of about half the backup's size,
  and a backup there is no room for is refused up front. One that cannot be migrated, or lacks a
  table, is refused with nothing replaced.
  Everything a service start does to a database is done to the backup where it lies, and its
  settings are read there too, before anything is replaced, so nothing is left to fail once it is in
  place: the swap is one rename of the backup over the database, and monitoring, and whatever the
  pages read, pauses only for that moment. The restored database is put in SQLite's WAL
  mode, where reading the history never holds up a ping round's write. A backup also brings the size
  limit of the install it was taken on, whose disk may have been bigger: one this disk cannot safely
  hold, or none, is lowered to the safe limit as the backup goes in, and the overlay says so, with
  how much of the restored history is over it. The restore keeps all of it, and the rounds after it
  prune that much, oldest first, a slice a round. No copy of the database being replaced is kept,
  even for that moment, so the disk is left holding the restored database alone, and a restore
  cannot be undone afterwards: download a backup first if the current database may be wanted again.
  A `hostpinger.db.pre-restore` that an earlier version's restore kept beside the database is left
  alone; delete it by hand once it is not wanted. Unlock to restore; with a password set, the
  restore asks for the current password first, in an overlay like the one that unlocks, before the
  file is chosen. Once it is chosen, the overlay shows how far the upload has got, then the check
  and the swap as they happen, and then what came of it. The check reads the whole backup, with
  about how far it has got for one of 40 MB or more, and takes a few seconds a gigabyte. A backup
  larger than 2 GB can take minutes for each gigabyte past the second on a machine without the
  memory to hold the file: SQLite reads only a file's first 2 GB the fast way.
- **One at a time, and nothing else meanwhile** — one backup or restore runs at a time: another
  asked for meanwhile, from any browser, is turned away with what is under way. From the moment
  **Download backup** or **Restore backup…** is pressed until the snapshot is written or the
  restore has ended, no browser can change anything: hosts, settings and the password are all
  refused, the dialogs open on the Hosts page are closed, with whatever was typed into them, and
  the top right of every page says which of the two is under way. Monitoring carries on, and
  everything can still be read. That is what lets a restore ask once whether its browser is
  unlocked, and for the current password: no password can be set or changed between the asking
  and the database being replaced, so a restore cannot take away a password set after it started.
  Whoever would set one meanwhile is told a restore is under way, and sets it afterwards. Each
  step that waits for somebody — the current password, the choice of the file, the backup's
  password — says how long it has left and closes itself after five minutes, giving up the backup
  or the restore, so an overlay left open does not hold everyone out. The work itself, a copy, an
  upload or a migration, takes what it takes.
- **Security** — whether a password is set, and the way to `/password` to set, change or remove
  one.

### Locking

A single password, and no accounts. It covers everything that changes something: adding, editing,
deleting, pausing and resuming hosts, and saving any setting. Everything else — the host list, the
graph, the settings as they stand, this page, `/health` — is readable by anyone who can reach the
service, locked or not.

- **Unlocking happens in an overlay**, over whatever page is open, the way adding or editing a host
  does. The **Locked** button in the top right opens it, as does the *Unlock* offered wherever a
  page has had to disable something; **Unlocked** opens the same overlay to lock again. Escape or a
  click outside closes it without doing anything.
- **No password is set by default**, and nothing is locked until one is. A HostPinger that nobody
  has given a password behaves exactly as it did before the feature existed, and says so on the
  Configuration page.
- **Unlocking is per browser and lasts until that browser is closed** or the service restarts, or
  until twelve hours pass in which it loads no page. It is not remembered any longer than that, and nothing is remembered
  about who unlocked it — there is nobody to remember. Locking applies from the next page each open
  window loads, so a window left sitting on the host list keeps what it had until it is used again.
  **Lock** forgets the unlock in that browser only; a copy of its cookie taken off the network goes
  on working until those twelve hours run out, the password changes or the service restarts, so
  changing the password or restarting the service is how to end every unlock at once.
- **Changing the password locks every browser again**, including the one that changed it, which is
  signed straight back in under the new one. Removing it unlocks everything for everyone. So does
  restoring a backup that brings a password, whichever password it is: every browser is locked
  until it is unlocked with the backup's.
- **A backup or a restore holds every browser out while it is under way**, unlocked or not; see
  *One at a time* under Configuration. That ends no unlock: after a backup every browser is as it
  was.
- **Whatever could take the password over asks for it again**, even in an unlocked browser, so that
  a browser left open and walked away from is not enough: changing or removing it, downloading a
  backup, which carries its hash, and restoring one, which puts the backup's password, or none, in
  its place.
- **Wrong passwords are made to wait.** The first three cost nothing, so mistyping a password from
  memory is free. Each one after that doubles the wait before another guess from the same address
  is looked at — five seconds, then ten, then twenty, and so on up to an hour, where it stops. That
  turns an unattended run through a word list into a couple of dozen guesses a day from any one
  address — but only per address: somebody guessing from many, or rotating through an IPv6 range,
  gets that many times more, so a password guarding a service reachable from the internet still
  has to be a strong one. The right
  password is turned away along with the wrong ones while a wait stands; getting it right once the
  wait is over clears the tally, as does leaving the password alone for an hour afterwards. The
  current password given to change or remove it, or for a backup or a restore, counts against the
  same tally, so none of them is a way round it, and an empty box is never counted as a guess. A
  backup's own password, which a restore asks for as well, is not counted: it is checked against
  the hash inside the uploaded file, which whoever has the file can try passwords against anyway.
  Nothing is written to disk, so restarting the service forgets every tally.
- **The overlay counts the wait down**, second by second, and holds its **Unlock** button back until
  it has run out — so a wait is something to watch rather than something to keep trying at. Closing
  the overlay and opening it again during one picks the countdown up where it is. The `/unlock` page
  reached directly gives the same wait as a number, but does not count it down: it has no live
  connection to the service, which is what lets it write the cookie an unlock is made of.
- **The wait is per address**, so that somebody guessing cannot shut everybody else out of their own
  monitoring. Behind a reverse proxy every visitor arrives from the same address, and there it is in
  practice one wait for the whole service. A whole IPv6 /64 counts as one address, since a single
  machine there usually has billions to guess from.
- **Every attempt is logged.** A wrong password — on the unlock page, as the current password
  anywhere it is asked for, or as a backup's on a restore — is a warning naming the address it came
  from, and unlocking, setting, changing and removing it, downloading a backup and restoring one are
  recorded beside them, so a run of failures can be read against whether any of them worked. A run
  long enough to earn a wait says so on its own line, once per wait rather than once per attempt, so
  nobody can fill the journal by guessing. The address is the one the connection was opened from,
  which behind a reverse proxy is the proxy: no forwarded headers are trusted, because a tally kept
  against a header anyone can set is no tally at all. Passwords themselves are never written to the
  log.
- **The password is stored hashed** — PBKDF2 over a random salt — in the database, and only ever
  compared against. There is nothing to read back out of it, which also means a forgotten one
  cannot be recovered — it can only be removed. Run the service's own executable with
  `--remove-password` and every action is unlocked again:

  ```
  sudo systemctl stop hostpinger
  sudo /usr/lib/hostpinger/HostPinger --remove-password
  sudo systemctl start hostpinger
  ```

  Stopping first matters: the running service answers from memory and only reads the removal on
  its next start. The command finds the database the way the service does, so a deployment that
  moved it in the environment file must pass the same `Pinger__DatabasePath` in the command's
  environment. The removal is recorded the way the Password page records one, so a password
  configured in the environment or `appsettings.json` is overridden rather than uncovered.
- **It travels in the clear over plain HTTP**, which is how the service is normally reached. On a
  network where that matters, put something that terminates TLS in front of it. The password stops
  a passer-by changing the monitoring; it is not a defence against someone watching the wire.

## How the monitoring works

- Every enabled host is pinged once per interval, all of them in parallel, and each attempt is
  stored with its timestamp and either a round-trip time or nothing at all.
- Each address is resolved before it is pinged, under its own timeout, and the ping goes to the
  resolved address so nothing is looked up twice.
- A ping that reaches a known address but cannot be completed — a silent host, or a socket the
  operating system refuses — is recorded as unanswered rather than abandoning the round, so one
  bad host cannot cost every other host its data point.
- A name that will not resolve is different, and records no ping attempt at all: nothing was asked
  of the host, so there is nothing to store about its reachability, and storing a missed ping
  would show up later as an outage invented out of a name that does not resolve. What is recorded
  instead is the failed lookup itself — the address, the moment, and which way it failed — against
  the address rather than the host, which is what the *Resolver errors* page reads. The host is
  tried again the next round. Either failure is logged at most once every 15 minutes per address.
- Downtime is measured between the answered pings on either side of an outage, from the last
  moment the host was known reachable to the moment it answered again. That is deliberately the
  widest window the recorded attempts support: an outage that began while the service itself was
  stopped is reported from when the host was last seen up, rather than from when monitoring
  resumed.
- An outage is a run of missed pings that outlasted the *Retry attempts* allowed; shorter runs are
  passed over, back to the last run that did. The retries are inside the outage once one is
  reported, because they are time the host was not answering — the setting decides whether an
  outage is reported, not when it started.
- Sending an ICMP echo is privileged, and a refused socket looks exactly like an unreachable host
  once the ping has failed. The service therefore pings loopback at startup and reports in the log
  whether ICMP is usable at all, so a permissions problem is not mistaken for every host going
  down at once.

## Storage

- One SQLite file holds the hosts, every ping attempt and every failed lookup. Its schema is
  migrated automatically at startup, so an upgrade needs no separate step. A release that adds or
  rebuilds an index, or rebuilds the table of ping attempts itself, does it over the history
  already recorded — on a database near its size limit that is the one kind of upgrade that takes
  noticeable time, a minute or two, and longer on a slow machine. The pages answer meanwhile, with
  a banner saying the database is being opened in place of the page, a page left open across the
  restart included, and no pings are recorded until it is done. An upgrade needs about half the database's size free on its disk while it
  runs; with less, it waits, the banner says how much it needs, and the disk is measured again
  every minute until there is room. A start interrupted anyway — a reboot, a stop — leaves nothing
  to repair: the next start begins that migration again.
- Once upgraded, a database can't be opened by an earlier version than the one that upgraded it,
  when the upgrade changed how it is stored. Going back means stopping the service, putting a
  backup file made before the upgrade in place of the database file, and installing the earlier
  version, which loses the history recorded since; a restore from the Configuration page would
  upgrade the backup again. A version that finds its database upgraded by a newer one refuses it and says so, rather than
  failing; 1.14.0 and earlier don't check, and fail at startup.
- Each attempt's time is stored as milliseconds since 1970 (Unix time), six bytes, rather than as
  text, which roughly halves what the history takes: the same size limit holds about twice as many
  days. SQLite's own date functions read it, as in
  `SELECT datetime(TimestampUtc / 1000, 'unixepoch') FROM PingAttempts`.
- The file runs in SQLite's WAL mode, where reading the history never holds up a ping round's
  write; an install upgraded from an older version is switched at its first start, once any
  migration is done. The most recent writes then sit in `hostpinger.db-wal` beside the file until
  a checkpoint folds them in, so copy the database with the Backup button on the Configuration
  page or with the service stopped, never by copying `hostpinger.db` alone while it runs. Keep it
  on a local disk: WAL mode does not work over a network share.
- The settings edited on the Configuration page, and the hashed password if one is set, live in a
  small table inside the same file. It holds only what has been changed from the defaults, so a
  default improved by a later release shows through for everything nobody has touched — and a
  backup of the one file carries the settings and the password along with the history.
- Pruning deletes the oldest recorded history in batches until the file is back under the limit,
  and the file is vacuumed incrementally as it goes so the space is actually returned rather than
  left as free pages. Ping attempts and resolver errors are trimmed alike, so whichever of them is
  filling the file, the limit holds — an address that never resolves records a failure every round
  for as long as it stays configured.
- Resolver errors are kept for 30 days on top of that, and dropped past it on the next ping round
  whatever the size limit allows. Ping attempts have no such window: they are kept for as long as
  the file has room for them, since the graph and the downtime figures read the whole history.
- Everything is local. Nothing is sent anywhere, and there is no external dependency beyond the
  hosts being pinged.

## Running as a service

- It runs as the systemd unit `hostpinger`, and starts with the machine.
- The database — settings included — and the data protection keys live under
  `/var/lib/hostpinger`. Both survive an upgrade or an uninstall. The keys are what let a form
  that was open when the service went down, such as the unlock page, still be sent once it is back.
  A restart, an upgrade or a runtime update included, locks every browser that was unlocked.
- `/health` answers for liveness probes. It deliberately touches nothing, so a pruning pass
  holding the database busy is not read as an unhealthy service. It answers while the service is
  still opening its database too, so that a long upgrade is not read as an unhealthy service
  either, saying how far the start has got in place of `Healthy`: `Opening`, `WaitingForRoom`
  (an upgrade waiting for disk space) or `Refused` (a database from a newer version). systemd
  likewise sees the service as started once its web server answers, before the database is open;
  the service stays up while it waits or refuses, to say so on its pages.
- Timestamps are rendered on the server, so the time zone the service runs in is what everyone
  viewing the UI sees.

<!-- END: about -->

## Installing on Fedora

### From the package repository

Every release is indexed as a dnf repository, which is what makes `dnf upgrade` work afterwards —
a release attached to a tag is a file to fetch, not something dnf can poll.

```bash
sudo dnf config-manager addrepo --from-repofile=https://gr584.github.io/HostPinger/hostpinger.repo
sudo dnf install hostpinger
sudo systemctl enable --now hostpinger
```

`hostpinger-selinux` comes along with it. It carries a policy module that labels the service
launcher so that systemd starts it in a service domain, and on an enforcing machine it is what
makes the service work at all — see [SELinux and the service domain](#selinux-and-the-service-domain).
It is a weak dependency rather than a hard one, so a machine with SELinux disabled can remove it
without taking the application with it.

On dnf4 the first line is `sudo dnf config-manager --add-repo <same url>`. From then on the package
moves with the rest of the system:

```bash
sudo dnf upgrade hostpinger
```

The packages are signed and the repository sets `gpgcheck=1`, so dnf asks to import the key the
first time it fetches from it. The fingerprint to expect is

```
D416 D7AA C202 68A1 398D  5DC5 A573 4F40 6392 00AE
```

A machine that added the repository before signing was turned on still holds a repo file saying
`gpgcheck=0`, and dnf never refreshes those — re-run the add step above to pick up verification.
x86_64 only — the spec sets `ExclusiveArch`, since the tarball holds a linux-x64 publish.

Then carry on from [Install and run](#install-and-run) for the parts the package deliberately
leaves to you, the firewall among them.

### Build the package

Needs the .NET SDK, the RPM build tooling and the SELinux policy sources. On the build machine:

```bash
sudo dnf install -y dotnet-sdk-10.0 rpm-build systemd-rpm-macros selinux-policy-devel systemd
bash HostPinger.LinuxInstaller/build-rpm.sh
```

`selinux-policy-devel` compiles the policy module and brings make, m4 and checkpolicy with it.
`systemd` is there only to satisfy a build dependency the SELinux macros declare — the pkgconfig
file they ask for ships in that package rather than in `systemd-devel`, which is not what the name
suggests.

The version comes from the git history via GitVersion, so the build needs a full clone rather than
a shallow one. Where that is not available — an unpacked archive, or a CI checkout that has not
fetched the history — supply it directly:

```bash
VERSION=1.4.0 bash HostPinger.LinuxInstaller/build-rpm.sh
```

Two packages come out of it: the application in
`HostPinger.LinuxInstaller/build/rpmbuild/RPMS/x86_64/`, and the policy module beside it in
`RPMS/noarch/`, the module being the same file whatever the architecture.

### Install and run

```bash
sudo dnf install ./HostPinger.LinuxInstaller/build/rpmbuild/RPMS/*/hostpinger*.rpm
sudo systemctl enable --now hostpinger
```

The UI is then on port 8080, on every interface. Check that it came up cleanly:

```bash
systemctl status hostpinger
journalctl -u hostpinger -f
```

The lines worth looking for are `ICMP is available` and `Now listening on`. If ICMP is *not*
available the service says so explicitly and explains what to grant — see
[How ICMP is permitted](#how-icmp-is-permitted).

Fedora does not open the port for you:

```bash
sudo firewall-cmd --permanent --add-port=8080/tcp && sudo firewall-cmd --reload
```

### Where things live

| Path | Contents |
| --- | --- |
| `/usr/lib/hostpinger/` | The application. Replaced wholesale on upgrade. |
| `/var/lib/hostpinger/` | Database, saved settings, data protection keys. Created by systemd; uninstalling never removes it. |
| `/etc/sysconfig/hostpinger` | Port, time zone, runtime diagnostics switch. Survives upgrades. |
| `/usr/lib/systemd/system/hostpinger.service` | The unit. |
| `/usr/share/selinux/packages/targeted/hostpinger.pp.bz2` | The policy module, from `hostpinger-selinux`. Loaded into the policy store on install. |

The package requires `aspnetcore-runtime-10.0` from the Fedora repositories, so the runtime is
patched with the distribution rather than bundled. An update to that runtime restarts the service
at the end of the dnf transaction that installs it. The running service would otherwise keep the
old runtime in memory, unpatched, until something else restarted it. A service you have stopped
stays stopped. Like any restart, it locks every browser that was unlocked.

## Installing on Debian

Debian 13 (trixie), amd64.

### From the package repository

Debian ships no .NET of its own, so Microsoft's repository comes first — it is where the
`aspnetcore-runtime-10.0` the package depends on is published:

```bash
curl -fsSLO https://packages.microsoft.com/config/debian/13/packages-microsoft-prod.deb
sudo dpkg -i packages-microsoft-prod.deb
```

Then the HostPinger repository, which is one file: the key travels inside it, so there is no
keyring to install and nothing is added to apt's global trust store.

```bash
sudo curl -fsSL -o /etc/apt/sources.list.d/hostpinger.sources \
  https://gr584.github.io/HostPinger/hostpinger.sources
sudo apt update
sudo apt install hostpinger
```

Installing enables and starts the service, as a Debian package is expected to, so there is no
`systemctl enable` step to follow. From then on the package moves with the rest of the system:

```bash
sudo apt upgrade hostpinger
```

An update to Microsoft's ASP.NET Core or .NET runtime restarts the service too, at the end of the
apt run that installs it. The running service would otherwise keep the old runtime in memory,
unpatched, until something else restarted it. A service you have stopped stays stopped. Like
any restart, it locks every browser that was unlocked. Debian does not install Microsoft's updates by itself unless you have set that up: unattended-upgrades
takes only Debian's own archives by default, so either run `apt upgrade` or add
`"origin=microsoft-debian-trixie-prod trixie";` to its `Unattended-Upgrade::Origins-Pattern`.

apt does not verify signatures on packages — a deb carries none — it verifies the repository's
signed `InRelease`, against the key pinned in the sources file above. It is the same key the
Fedora packages are signed with, so the fingerprint is the same one printed there. Altering a
published package is caught by the checksum that index carries.

There is no counterpart to `hostpinger-selinux`. Debian confines services with AppArmor, which
leaves one having no profile unconfined, so nothing extra is needed for the service to run.

Then carry on from [Install and run](#install-and-run-1) for the parts the package deliberately
leaves to you, the firewall among them.

### Build the package

Needs the .NET SDK, which on Debian means adding Microsoft's repository as above, and the Debian
build tooling:

```bash
sudo apt install -y dotnet-sdk-10.0 dpkg-dev debhelper build-essential
bash HostPinger.LinuxInstaller/build-deb.sh
```

The version comes from the git history via GitVersion, exactly as the RPM's does, and can be
supplied directly where that history is not available:

```bash
VERSION=1.4.0 bash HostPinger.LinuxInstaller/build-deb.sh
```

One package comes out, in `HostPinger.LinuxInstaller/build-deb/`. It is deliberately unsigned:
the signature that matters is applied to the repository index when the release is published, not
to the file.

The unit and the environment file are not maintained twice. `build-deb.sh` derives both from the
copies the RPM installs — `EnvironmentFile` moves to `/etc/default/hostpinger`, and the firewall
note stops naming `firewall-cmd` — and fails the build if either edit stops matching, since a
silently unmodified unit would read a path Debian never installs.

### Install and run

```bash
sudo apt install ./HostPinger.LinuxInstaller/build-deb/hostpinger_*_amd64.deb
```

The service is already running by the time that returns, with the UI on port 8080 on every
interface. Check that it came up cleanly:

```bash
systemctl status hostpinger
journalctl -u hostpinger -f
```

The lines worth looking for are `ICMP is available` and `Now listening on`. If ICMP is *not*
available the service says so explicitly and explains what to grant — see
[How ICMP is permitted](#how-icmp-is-permitted).

Debian enables no firewall by default. Where one is running, the port is yours to open:

```bash
sudo ufw allow 8080/tcp
```

### Where things live

| Path | Contents |
| --- | --- |
| `/usr/lib/hostpinger/` | The application. Replaced wholesale on upgrade. |
| `/var/lib/hostpinger/` | Database, saved settings, data protection keys. Created by systemd; neither removing nor purging the package deletes it. |
| `/etc/default/hostpinger` | Port, time zone, runtime diagnostics switch. A conffile, so local edits survive upgrades. |
| `/usr/lib/systemd/system/hostpinger.service` | The unit. |

An edited `/etc/default/hostpinger` is kept on upgrade, but when a release changes the packaged copy
as well, dpkg asks which of the two to keep. An unattended `apt-get -y` can't answer, so it stops
there: the new version is left unpacked but not configured, and the old one goes on running until
someone answers. An automatic update keeps the edited copy without asking if it passes
`-o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold`; the packaged copy then
arrives beside it as `/etc/default/hostpinger.dpkg-dist`.

The package depends on `aspnetcore-runtime-10.0` from Microsoft's repository, so the runtime is
patched by its publisher rather than bundled here.

## Environment configuration

Ping interval, the two timeouts and the database size limit belong to the running service and are
edited on the Configuration page, as described above. Everything else is environment configuration:

| Variable | Purpose |
| --- | --- |
| `ASPNETCORE_HTTP_PORTS` | Listening port, on every interface. 8080 in the shipped environment file. |
| `TZ` | Time zone for displayed timestamps. They are rendered server-side, so this decides what users see. |
| `Security__AllowedHostNames` | Further names the web UI answers to, separated by semicolons. See [Names the service answers to](#names-the-service-answers-to). |
| `Pinger__DatabasePath` | Database location. Defaults to `/var/lib/hostpinger/hostpinger.db`. |
| `DOTNET_EnableDiagnostics` | `0` in the shipped environment file, which keeps the runtime from opening a debugger transport and a diagnostics socket a service does not need. See below. |

They live in `/etc/sysconfig/hostpinger` on Fedora and `/etc/default/hostpinger` on Debian — one
file, under the name each distribution expects — and take effect on `systemctl restart hostpinger`.
Both packages leave the file alone on upgrade.

Neither package opens the port in a firewall, so a changed port is one to open by hand wherever a
firewall is running.

### Names the service answers to

HostPinger is meant to be reached on a local network, and it only answers requests that name it the
way a local network does:

- its address, IPv4 or IPv6;
- a name without a dot, such as `monitor` or `localhost`;
- a name under a suffix that public DNS does not hand out: `.local`, `.lan`, `.home.arpa`,
  `.internal`, `.localdomain`, `.home`, `.corp`, `.test` and `.localhost`;
- what its machine is called, with its domain where the system knows one.

A request under any other name gets a 400 that says so and names the setting below, instead of the
page, and the first one for each name is a warning in the service's log.

This is what stops a website reaching the UI through a browser on the same network, which keeping
the service off the internet does not: the site points a name of its own at the service's address,
and the browser, which can reach that address, then treats the service as part of the site. Such a
page could read whatever anyone on the network can read, and on a HostPinger without a password
change it too. It has to arrive under a name its owner holds in public DNS, though, and none of the
names above can be held there.

A service reached by a full name, such as `hostpinger.example.com`, has to be told that name:

```
Security__AllowedHostNames=hostpinger.example.com;monitor.example.org
```

`*.example.com` stands for every name under `example.com`, though not `example.com` itself. A lone
`*` answers to every name, as releases before this one did, and gives the protection up; the
service says so in its log at every start. The setting is read from the environment or
`appsettings.json` only, never from the database, so restoring a backup cannot change it.

Behind a reverse proxy the name checked is the one the proxy sends on. Most send the service's own
address unless told otherwise, which HostPinger answers to whatever the browser asked the proxy
for, so there it is the proxy that has to turn unknown names away: in nginx, a `server_name` for
the real name and a default server that refuses the rest. A proxy that passes the browser's name
through (`proxy_set_header Host $host`) leaves the check to HostPinger, which then needs the name
listed as above.

## How ICMP is permitted

Sending an ICMP echo is privileged, and the service deliberately does not run as root. The systemd
unit grants it exactly one capability, `CAP_NET_RAW`, and nothing else.

This matters more than it might appear. A refused ICMP socket is indistinguishable from an
unreachable host once the ping has failed — both are recorded as no reply — so a permissions
problem would otherwise look like every monitored host going down at once. The service therefore
pings loopback at startup and reports the result, at error level if it cannot.

Some distributions, Fedora among them, already permit unprivileged ICMP through
`net.ipv4.ping_group_range`. That does not make the capability redundant, because the sysctl governs
the *datagram* ICMP socket and .NET's `Ping` asks for a *raw* one, which is `CAP_NET_RAW` or
nothing. Where the raw socket is refused, .NET falls back to running `/usr/bin/ping` as a subprocess
and reading back what it prints — so on Fedora the pings usually still work, at the cost of a
process per host per round. On RHEL and Debian, which do not open the sysctl, the capability is what
makes the service work at all.

### SELinux and the service domain

Both halves of that — the raw socket and the fallback — depend on which domain the service runs in,
and left alone it is the wrong one. `/usr/lib/hostpinger/HostPinger` is labelled `lib_t`, as
everything under `/usr/lib` is, and systemd transitions into a service domain only for a binary
labelled the way an ordinary service binary is. An unlabelled launcher leaves the unit in `init_t`,
systemd's own domain, which is granted neither the raw socket nor the exec of `/usr/bin/ping`.

That is what `hostpinger-selinux` is for. The module it carries holds no rules at all — its entire
content is one file context:

```
/usr/lib/hostpinger/HostPinger    --    system_u:object_r:bin_t:s0
```

The transition follows from the label, and both denials go with it. On a stock policy the service
then runs as `unconfined_service_t` and is confined by the unit's own hardening rather than by
policy, which is where a third-party service without a policy of its own normally sits. Only the
launcher is labelled: the assemblies and web assets beside it are read and never executed, and
`lib_t` is right for those.

Where the module is missing, the journal says so:

```
SELinux is preventing HostPinger from execute_no_trans access on the file /usr/bin/ping.
```

`execute_no_trans` is permission to run a binary while staying in the domain you are already in.
Fedora's policy expects `/usr/bin/ping` to be entered by transitioning into the `ping_t` domain, and
that transition is not available to a unit running under `NoNewPrivileges=yes`, so the exec is
refused outright rather than redirected. The flag does not stop systemd starting the unit in a
service domain in the first place — plenty of confined services set it — it governs what the service
may transition into afterwards.

The denial is not cosmetic. A refused exec is reported by .NET as a failure to start a process
rather than as a failed ping, which is not the shape of failure the ping path expects, so the effect
is a service that will not stay up rather than one recording hosts as down. It also means the raw
socket was refused first, since a service that gets one never reaches for the binary.

What to check, in the order that answers it quickest:

```bash
rpm -q hostpinger-selinux                    # installed at all?
semodule -l | grep hostpinger                # loaded into the policy store?
matchpathcon /usr/lib/hostpinger/HostPinger  # bin_t, or still lib_t?
ps -eo label,comm | grep HostPinger          # the domain the service is actually in
```

`init_t` in the last of those is the whole problem, and installing the subpackage is the fix:

```bash
sudo dnf install hostpinger-selinux
sudo systemctl restart hostpinger
```

The restart is not redundant. Relabelling runs at the end of the transaction, by which point an
upgrade has already restarted the service — so the process running immediately afterwards is still
the one that started in the old domain. `journalctl -u hostpinger | grep ICMP` then says whether the
startup probe is satisfied, which is the point of the exercise: with the raw socket available there
is no subprocess left to deny.

A machine relabelled by hand before this subpackage existed carries a local rule saying the same
thing. It does no harm, and can be dropped once the module is in place:

```bash
sudo semanage fcontext -d /usr/lib/hostpinger/HostPinger
```

Failing all of that, allow the access as it stands — which is what the denial message itself
suggests:

```bash
sudo dnf install -y policycoreutils-devel
sudo ausearch -c HostPinger --raw | audit2allow -M hostpinger-local
sudo semodule -X 300 -i hostpinger-local.pp
```

Read the generated `hostpinger-local.te` before installing it. audit2allow writes a rule for every
denial it is handed, so an audit log holding unrelated ones produces a broader module than intended.

## SELinux and the .NET debug pipe

The same domain produces a second denial, unrelated to pinging and stranger-looking than it is:

```
SELinux is preventing .NET DebugPipe from read access on the fifo_file clr-debug-pipe-217546-26891892-in.
```

`.NET DebugPipe` is a thread inside the runtime rather than anything HostPinger runs, and the number
in the pipe's name is the pid of the process being denied. Every .NET process on Linux creates a
pair of FIFOs and a diagnostics socket as it starts, then waits on one of the FIFOs for a debugger
to attach. `init_t` is granted nothing on a `fifo_file`, so the runtime is refused the pipe it
created a moment earlier — on the unit's own tmpfs, which is what `PrivateTmp=yes` provides.

Unlike the exec denial this one is cosmetic: the thread is a background listener, and the service
starts, pings and serves without it. Its value is as evidence — it means the service is running in
`init_t`, so `hostpinger-selinux` is missing or was never loaded, and it recurs on every restart
until that is dealt with.

The service has no use for the transport in any case, so `/etc/sysconfig/hostpinger` ships with:

```
DOTNET_EnableDiagnostics=0
```

which stops the debugger transport, the diagnostics socket and the profiler being created at all.
Nothing is given up by it — `PrivateTmp=yes` already puts the socket beyond the reach of
`dotnet-counters` and `dotnet-dump` unless they are run inside the service's namespace.

The RPM never overwrites that file, so an installation predating this setting keeps its own copy and
goes on logging the denial. The new default arrives beside it as `/etc/sysconfig/hostpinger.rpmnew`;
adding the line by hand and restarting comes to the same thing.

## Development

```bash
dotnet run --project HostPinger        # http://localhost:5041, database under HostPinger/Data
dotnet test HostPinger.Test            # the library and the service logic
dotnet test HostPinger.UITest          # the web UI, some of it through a real browser
dotnet run -c Release --project HostPinger.Benchmarks   # the database calls the pages make, timed
```

`HostPinger.UITest` drives Chrome or Chromium against an instance of the application it starts
itself, on a spare port and with a database in a temporary directory, so a run touches neither the
development data nor an installed service's. It uses whichever browser is already installed rather
than downloading one; where there is none, those tests report why and are ignored instead of
failing — unless `HOSTPINGER_REQUIRE_BROWSER` is set, as CI sets it, when they fail.

The development profile keeps its database and settings inside the working tree, so a local run
never touches an installed service's data.

The web project does not touch the database itself. Every read and write lives in
`HostPinger.Core`, behind a named method the pages call — `HostStore`, `DatabaseReads`,
`UserSettingsStore`, `HostPingerDatabase` — for two reasons. Microsoft.Data.Sqlite does no
asynchronous I/O, so a query a component runs holds the page's circuit for as long as it takes,
and a page that refreshes on a timer stops answering altogether once a read outlasts the period;
`HostPinger/Components/PageReads.cs` describes what that looked like against a production-sized
database. And a write made from a page is one only a browser can test, where the same write in
Core has unit tests of its own.

The build holds that line, so a page that reaches for a context fails instead of relying on review
to notice:

- `HostPinger/BannedSymbols.txt` lists Entity Framework, Microsoft.Data.Sqlite, SQLitePCL, the
  ADO.NET base types every provider's connection derives from, and Core's own context and
  migrations, and the banned-API analyzer reports any use of them as error RS0030 — in the editor
  as it is typed, and in every build and publish.
- `WebProjectTests` reads the same list against the compiled web project and fails on any
  reference to what it names. That covers what the analyzer does not see, such as a factory
  injected only to be handed on to a Core service. Core's helpers that take a context are
  internal to it, so handing one to them does not even compile.
- `HostPinger.csproj` names every package the web project may reference, and restore and build
  fail on any other, as they do on a DLL referenced by its path or a reference to any project but
  Core. A ban list can only ban what the project already contains, so this is what keeps a new
  data library — System.Data.SQLite, Dapper and the like — out. A package with nothing to do with
  the database is one line added to that list; one that reads or writes it belongs in Core.
  `WebProjectTests` holds the compiled assembly's references to the same list, the shared
  frameworks and Core, which also catches a library reached through Core's own references.

CI builds and tests on every push. The RPM job runs inside a `fedora:45` container using the .NET
SDK that Fedora packages, rather than on a generic runner with the SDK from Microsoft: the two are
different feature bands and do not accept identical source. Building on the target distribution is
what catches that.

The three build jobs (test, rpm and deb) run independently so that a push reports every kind
of failure at once. Pushing a `v*` tag additionally runs a release job, which requires all three to
have passed and attaches the RPM and the deb to a GitHub release — a tag carrying a
prerelease suffix is marked as such rather than becoming the current release — after which the repo
job publishes the dnf and apt repositories to GitHub Pages. The benchmark job runs on pushes and
pull requests but not on tags, and gates nothing.

A release's notes are written as the work lands rather than at the tag. GitHub generates notes of
its own from merged pull requests, but changes here go to main directly, so those come to little
more than a compare link. A commit that changes what users see or have to do therefore ends with a
`Release-note:` trailer, in the closing block beside any `Co-Authored-By:`, saying so in a sentence
or two written for them, with a space at the start of each continuation line:

```text
Release-note: Deleting a host pauses it first, then removes its history in batches without
 freezing the page.
```

Tests, CI, benchmarks and refactoring get none. The notes job collects these trailers from every
commit since the last release that was not a prerelease, and on a tag adds the tag's own message
below its first line, for whatever belongs to the release as a whole. The release job puts the
result above GitHub's notes. The notes job runs on every push too, and its summary page shows what
a tag at that commit would publish. To give a release a message of its own, write it to a file after
a first line such as `HostPinger 1.15.0` and a blank line, and tag with:

```bash
git tag -a v1.15.0 --cleanup=whitespace -F notes.md
```

Without `--cleanup=whitespace`, git takes a Markdown heading in the file for a comment and drops it.
A lightweight tag (`git tag v1.15.0`) has no message, and its release carries the trailers alone.

### Benchmarks

`HostPinger.Benchmarks` times the calls the pages make into `HostPinger.Core` with BenchmarkDotNet:
the Hosts summary, opening and refreshing the graph, the Configuration and Resolver errors reads,
the changes `HostStore` and `UserSettingsStore` make, writing a backup's snapshot with a ping round
landing alongside it, checking a backup and restoring one, the round after the size limit is
lowered, ten rounds on a nearly full disk, opening the database at startup, and
upgrading it from the schema the last release left, which is what the first start of a new release
does; while no migration has been added since that release, that last one has nothing to do. Each
benchmark starts from a fresh copy of a seeded database shaped like the production one the page
freezes were found on: 21 hosts pinged every ten seconds for 48 days, 8.3 million attempts, with two
hosts in outages still running after 41 and 20 days, outages of hours that ended, network-wide
outages shared across hosts, and flapping and lossy links. Only the counts and patterns come from
production; every host is named for its pattern, at an address that reaches nothing. The resolver
errors are the one addition: production's had been pruned away, so the seed writes the ones the
current build records for the gaps its network outages left.

```bash
dotnet run -c Release --project HostPinger.Benchmarks -- seed           # seed the database only
dotnet run -c Release --project HostPinger.Benchmarks                   # every benchmark
dotnet run -c Release --project HostPinger.Benchmarks -- --anyCategories Graph --iterationCount 3
```

Seeding takes about a minute, and the result is kept under `HostPinger.Benchmarks/bin/BenchmarkData`,
named for a hash of the planned history and the latest migration, so a change to either seeds it
again; `-- seed --rebuild` forces that, and `HOSTPINGER_BENCHMARK_DATA` moves it. Keep it on disk
rather than on a tmpfs, which holds the gigabyte in memory and makes every read look free.

The page reads and writes land a ping round before each iteration, as one would land between two
clicks; startup and the delete with its history start from an unchanged copy instead. The reads also
run with the file dropped from the page cache, which is how they behave on a service whose database
the rest of the machine has pushed out of memory. Those cold cases need Linux and are left out
elsewhere. The delete with its history runs one warmup and five iterations, since each needs a fresh
copy of the database, the backup and restore benchmarks one warmup and three, since each writes or
restores a gigabyte, and so do the round after the limit is lowered, which prunes the copy it runs
on, and the rounds on a nearly full disk, which delete from it; `--iterationCount` does not apply to
them. The results land in
`BenchmarkDotNet.Artifacts/results`, with every table together in `summary.md`.

CI runs them on every push to main and every pull request and puts `summary.md` on the run's summary
page, with the full reports attached as the `benchmarks` artifact. A runner is a shared virtual
machine, so read differences of a few tens of percent between runs as noise.

## Repository layout

| Project | Purpose |
| --- | --- |
| `HostPinger/` | Blazor Server web application and service host. |
| `HostPinger.Core/` | Pinging, storage, pruning, settings. |
| `HostPinger.Test/` | NUnit tests over the library and the service logic. |
| `HostPinger.UITest/` | NUnit tests over the web UI, driving a browser through Playwright. |
| `HostPinger.Benchmarks/` | BenchmarkDotNet benchmarks of the database calls the pages make, over a seeded production-shaped database. |
| `HostPinger.LinuxInstaller/` | Systemd unit and environment file, the RPM spec and SELinux policy module, the Debian packaging under `debian/`, and a build script for each package. |

Verified against Fedora 44 and Debian 13.
