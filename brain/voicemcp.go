package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

// mcpConfig is what -mcp runs with. -home is where setup.ps1 installed Delta's ears and voice; flags override it.
type mcpConfig struct {
	home, piper, voice, whisper, whisperModel string
	whisperFallback                           string // the whisper-server to run when whisper cannot, if any
	lang                                      string // what Delta hears and speaks: "en" or "fr" (lang.go)
	scene                                     string // the scene's address
	sceneSource                               string // the scene's project folder, to run it under dotnet watch, if any
	journal                                   string // where to record what Delta heard and said, if anywhere
	ollama, triage                            string // Ollama's address, and the model that sorts what Delta hears, if any
	hooks                                     string // where Claude Code's hooks post, if anywhere (hooks.go)
	fx                                        string // the effect on Delta's voice: "warm" or "none" (fx.go)
	noScene, mute, wakeOff                    bool
	threads, audioCtx                         int
}

// journal appends one JSON line per event, timestamped: what Delta heard and where it went, what Claude asked it to say
// and in answer to which utterance, and when Delta said it. It ties a spoken question to its spoken answer.
type journal struct {
	mu  sync.Mutex
	f   io.Writer
	seq int
}

// record writes one line. Each line carries the brain's pid, which tells two brains apart, and journal_seq and t_ms,
// with which a reader that tails the file, such as IX's ixctl, can resume and order events across its own restarts.
func (j *journal) record(event string, fields map[string]any) {
	now := time.Now()
	line := map[string]any{"t": now.Format(time.RFC3339Nano), "t_ms": now.UnixMilli(), "event": event, "pid": os.Getpid()}
	for k, v := range fields {
		line[k] = v
	}
	j.mu.Lock()
	defer j.mu.Unlock()
	j.seq++
	line["journal_seq"] = j.seq
	data, err := json.Marshal(line)
	if err != nil {
		return
	}
	j.f.Write(append(data, '\n'))
}

// runMCP is -mcp: Delta as Claude Code's voice, with Claude as its brain. It answers initialize at once and gets its
// voice, its ears and its window ready behind; until then say queues and listen says why it cannot hear yet. It
// returns when Claude Code closes its stdin, and Windows then stops every child with it.
func runMCP(c mcpConfig) {
	rpc := os.Stdout
	os.Stdout = os.Stderr // stdout carries JSON-RPC and nothing else
	logf := func(format string, args ...any) { fmt.Fprintf(os.Stderr, "delta: "+format+"\n", args...) }
	homePaths(&c)
	langs, err := languagesOf(c.lang)
	if err != nil {
		logf("%v", err)
	}
	lang := langs[0]

	var hearing sync.Mutex
	notHearing := errors.New("Delta is still starting: its ears (whisper.cpp) are loading. Try again in a few seconds.")
	m := &mcpServer{version: version, lang: lang, langs: langs, out: rpc, listenMin: 5 * time.Second, listenMax: 300 * time.Second}
	m.gate.window = 30 * time.Second // as the user asked: a conversation lives 30 s after its last sentence
	m.gate.follow = 30 * time.Second
	m.gate.off = c.wakeOff
	if c.triage != "" {
		m.triage = ollamaTriage(c.ollama, c.triage, lang)
		m.triageMax = 4 * time.Second
		m.facts, m.smallModel = ollamaFacts(c.ollama, c.triage, lang), c.triage
		go func() {
			start := time.Now()
			if err := warmTriage(m.triage, lang); err != nil {
				logf("triage: %v; what Delta hears goes to Claude", err)
				return
			}
			logf("triage ready: %s in %.1f s", c.triage, time.Since(start).Seconds())
		}()
		// Ollama unloads the model after its keep_alive, or for another model, and a load takes longer than the triage
		// waits: each sentence would then cancel the load the one before began. After a failure the model loads in the
		// background, without the sentence's deadline, and the next sentence finds it ready.
		var warming atomic.Bool
		m.rewarm = func() {
			if !warming.CompareAndSwap(false, true) {
				return
			}
			go func() {
				defer warming.Store(false)
				start := time.Now()
				if err := warmTriage(m.triage, lang); err != nil {
					logf("triage: %v", err)
					return
				}
				logf("triage awake again in %.1f s", time.Since(start).Seconds())
			}()
		}
	}
	m.ready = func() error {
		hearing.Lock()
		defer hearing.Unlock()
		return notHearing
	}

	if c.journal != "" {
		f, err := os.OpenFile(c.journal, os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0o600)
		if err != nil {
			logf("journal: %v", err)
		} else {
			j := &journal{f: f}
			m.record = j.record
			j.record("start", map[string]any{"version": version})
			m.about = " This Delta records what it hears and says, with each sentence's route and the triage's verdict, " +
				"one JSON line each, in " + c.journal + "."
		}
	}
	// One Delta at a time on this machine, whichever install or Claude Code session started it: one microphone, one
	// window, one voice. The newest brain takes over; the one it replaces tells its session, then stops.
	if lock, err := brainLock(); err != nil {
		logf("brain lock: %v", err)
	} else if err := takeOver(lock, os.Getpid(), 2*time.Second, func(other string) {
		logf("brain %s took over the microphone; stopping", other)
		m.note("stop", map[string]any{"replaced_by": other})
		m.notify("notifications/claude/channel", map[string]any{
			"content": "Delta stopped here: another Claude Code session started Delta (brain pid " + other + "), and only one " +
				"Delta runs at a time. Its say and listen tools no longer work in this session.",
			"meta": map[string]string{"event": "replaced"},
		})
		time.Sleep(300 * time.Millisecond) // lets the notice reach Claude Code before the pipe closes
		os.Exit(0)
	}); err != nil {
		logf("brain lock: %v", err)
	}
	if c.home != "" { // brains built before the machine-wide lock watch <home>\brain.pid: this stops them too
		os.WriteFile(filepath.Join(c.home, "brain.pid"), []byte(fmt.Sprint(os.Getpid())), 0o644)
	}

	s := startScene(c, logf)
	var muted atomic.Bool    // the user turned the computer's microphone off from the window
	var devices atomic.Int64 // how many devices listen to Delta through the phone gateway (remote.go)
	var gaia atomic.Value    // how the bridge to Gaia stands (ask.go), "" until this brain can see it
	gaia.Store("")
	var gaiaSeen atomic.Int64 // when an agent last listened for her, in Unix seconds, 0 for never
	greet := func() {         // what a window must know whatever it missed: its words (Words.cs), its two buttons, the phone, the version and Gaia
		s.greet(withBridge(map[string]any{"language": settingOf(m.languages()), "mic": !muted.Load(), "devices": devices.Load(), "version": version}, gaia.Load().(string), gaiaSeen.Load()))
	}
	greet()
	mo := &mouth{s: s, gate: &m.gate, mute: c.mute, queue: make(chan said, 32), record: m.note, lang: lang.code, langOf: m.spokenIn}
	mo.voiceIn = otherVoices(c, lang.code, logf, m.note)
	m.relanguage = func(ls []language, by string) { // the window's button, a sentence asking it aloud, or Claude's tool
		m.speakIn(ls)
		greet()
		s.send(map[string]any{"language": settingOf(ls)})
		if err := saveLanguage(c.home, settingOf(ls)); err != nil {
			logf("delta.json: %v", err)
		}
		m.note("language", map[string]any{"language": settingOf(ls), "by": by})
		for _, l := range ls { // loads the other voice now rather than at its first sentence
			go mo.voiceIn(l.code)
		}
	}
	// The window's Inviter button, once the gateway's secret is known (below).
	var invite func()
	var guestMic func(on bool)             // the window's guest badge, likewise
	var pairNew func()                     // the window's pairing card, opened with no code alive, likewise
	var tvAsk func(action, name string)    // the window's Caster button (tv.go), likewise
	s.asked = func(event map[string]any) { // the window's language, microphone and Inviter buttons
		if asked, ok := event["invite"].(bool); ok && asked && invite != nil {
			go invite()
			return
		}
		if action, ok := event["tv"].(string); ok {
			name, _ := event["tv_name"].(string)
			if tvAsk != nil && len(name) <= 100 {
				go tvAsk(action, name)
			}
			return
		}
		if asked, ok := event["pair"].(bool); ok && asked && pairNew != nil {
			go pairNew()
			return
		}
		if on, ok := event["guests_mic"].(bool); ok && guestMic != nil {
			go guestMic(on)
			return
		}
		if on, ok := event["mic"].(bool); ok {
			muted.Store(!on)
			greet()
			s.send(map[string]any{"mic": on})
			m.note("mic", map[string]any{"on": on, "by": "window"})
			return
		}
		setting, ok := event["language"].(string)
		if !ok {
			return
		}
		ls, err := languagesOf(setting)
		if err != nil {
			logf("the window asked for %q: %v", setting, err)
			return
		}
		m.relanguage(ls, "window")
	}
	if fx, err := effect(c.fx); err != nil {
		logf("%v; Delta speaks without an effect", err)
	} else {
		mo.fx = fx
	}
	m.speak = mo.speak
	m.holdMax = 2 * time.Second // a phone's copy came 0.2 to 0.5 s from the headset's, live
	m.ack, m.quiet = mo.ack, mo.quiet
	if !c.noScene && c.scene != "" { // Delta moves its window, walks its shelf and changes its face (window.go)
		m.tell = s.send
		if !c.wakeOff { // the ring that empties until the conversation ends, when « Delta » is needed again
			m.gate.changed = func(until time.Time) {
				s.send(map[string]any{"lease": max(0, time.Until(until).Seconds())})
			}
		}
		m.show = func(line map[string]any) { // a request for the window or its shelf brings back a window the user closed
			s.summon()
			s.send(line)
		}
	}

	// The robot shows how full Claude's context is, from the session's transcript, and when Claude Code compacts it,
	// from its hooks.
	h := &hooks{own: ownSession, logf: logf, maxCompact: 10 * time.Minute, lang: lang.code,
		compacting: func(trigger string) {
			m.note("compacting", map[string]any{"trigger": trigger})
			s.send(map[string]any{"compacting": true})
		},
		compacted: func(trigger string, seconds float64) {
			m.note("compacted", map[string]any{"trigger": trigger, "seconds": seconds})
			s.send(map[string]any{"compacting": false})
		},
		context: func(used, limit int) {
			s.send(map[string]any{"context": map[string]int{"used": used, "limit": limit}})
		},
	}
	m.busy = h.busy
	h.gesture = func(g gesture) { m.gesture(g, time.Now()) }

	// Another device speaks to Delta and hears it through a gateway on this computer, such as IX's (remote.go).
	rm := &remote{inEars: func(delta int) { m.earsHear("remote", delta) }, route: func(u utterance) (int, string) {
		id, where := m.heardAs(u, time.Now())
		logf("heard %q from another device in %d ms: %s", u.text, u.asr.Milliseconds(), where)
		if where == "ignored" || where == "dropped" || where == "local" {
			s.send(map[string]any{"state": "idle"})
		}
		return id, where
	}}
	if chime, err := chimeFile(os.TempDir()); err != nil {
		logf("remote: %v; no chime", err)
	} else {
		rm.chime = func() { // only while Delta is quiet: one sound stops another
			if !c.mute && mo.quiet() {
				mo.busy.Store(true) // the microphone does not hear the chime
				play(chime)
				mo.routed()
			}
		}
	}
	if secret, path, err := newRemoteSecret(); err != nil {
		logf("remote: %v; no other device can speak to Delta", err)
	} else {
		rm.secret = secret
		logf("remote: a gateway's secret is in %s", path)
	}
	var watching atomic.Int64
	var guestsHear atomic.Bool
	rm.watch = func(guests int, hear bool) { // the window's badge clears itself 60 s after the last post (Link.GuestsSeconds)
		s.send(map[string]any{"guests": guests, "guests_hear": hear})
		if watching.Swap(int64(guests)) != int64(guests) || guestsHear.Swap(hear) != hear {
			m.note("guests", map[string]any{"watching": guests, "hear": hear})
		}
	}
	guestMic = func(on bool) { // the gateway says the new state in its next /guests
		if err := rm.guestMic(gatewayGuestMic, on); err != nil {
			logf("guests' microphone: %v", err)
			return
		}
		logf("guests' microphone: on %v, as the window asked", on)
	}
	var pairing lastPairing // a window started later still shows the code while it lives
	s.recall = func() map[string]any { return pairing.line(time.Now()) }
	rm.pair = func(rows []string) { // the journal says that a link came, never which
		pairing.set(rows, time.Now())
		s.send(map[string]any{"pairing": map[string]any{"rows": rows, "seconds": pairingSeconds}})
		m.note("pairing", map[string]any{"seconds": pairingSeconds})
		logf("remote: a pairing link came; Delta's window shows its QR code behind the phone icon")
	}
	pairNew = func() { // the code comes through /link, as at the gateway's start (rm.pair)
		err := rm.pairNew(gatewayPairNew, time.Now())
		if errors.Is(err, errPairSoon) {
			return
		}
		if err != nil {
			logf("pairing: %v", err)
			m.note("pairing", map[string]any{"asked": true, "refused": err.Error()})
			return
		}
		logf("pairing: the window asked the phone gateway for a new code")
		m.note("pairing", map[string]any{"asked": true})
	}
	tvAsk = func(action, name string) { // the window shows what comes back: the Chromecast cast to, a choice, or why not
		line := rm.tv(gatewayTV, action, name)
		s.send(map[string]any{"tv": line})
		if action != "state" {
			m.note("tv", map[string]any{"asked": action, "on": line.On, "refused": line.Refused})
			logf("tv: %s: on %q, refused %q %s", action, line.On, line.Refused, line.Ended)
		}
	}
	invite = func() { // the journal says that an invitation came and until when, never its link
		link, until, err := rm.invite(gatewayInvite)
		var rows []string
		if err == nil {
			rows, err = qrEncode(link)
		}
		if err != nil {
			logf("invitation: %v", err)
			s.send(map[string]any{"invitation": map[string]any{"refused": invitationRefused(err)}})
			m.note("invitation", map[string]any{"refused": invitationRefused(err)})
			return
		}
		copied := copyText(link) == nil
		s.send(map[string]any{"invitation": map[string]any{"rows": rows, "seconds": max(1, time.Until(until).Seconds()), "copied": copied}})
		m.note("invitation", map[string]any{"until": until.Local().Format("15:04"), "copied": copied})
		logf("invitation: until %s; Delta's window shows its QR code", until.Local().Format("15:04"))
	}
	rm.listen = func(n int) { // the phone icon's screen lights while a device listens
		if devices.Swap(int64(n)) != int64(n) {
			greet()
			s.send(map[string]any{"devices": n})
			m.note("devices", map[string]any{"listening": n})
		}
	}
	h.remote = rm
	mo.onClip = rm.publish
	mo.aloud = rm.aloud
	m.attribute = rm.attribute
	rm.asks = newAsks() // Delta's requests to Gaia, and their answers, said as the say tool says them
	rm.asks.note = m.note
	rm.asks.say = func(text, by, mood, requestID string) (int, error) {
		id, _, err := m.sayAs(text, "", mood, "", by, map[string]any{"request_id": requestID})
		return id, err
	}
	m.followSay = rm.asks.said
	rm.asks.shown = func(bridge string, seen int64) {
		gaia.Store(bridge)
		gaiaSeen.Store(seen)
		greet()
		s.send(withBridge(map[string]any{}, bridge, seen))
		m.note("gaia", map[string]any{"bridge": bridge})
	}
	h.opened = rm.asks.show // only now can an agent listen, or be seen not to
	if c.hooks != "" {
		go h.serve(c.hooks)
	}
	go h.watch(5 * time.Second)
	m.pushed = func() { // Delta looks thoughtful while Claude works, and idle again if no answer comes
		s.send(map[string]any{"state": "thinking", "cost": paid})
		at := time.Now()
		time.AfterFunc(90*time.Second, func() {
			if !mo.spokeSince(at) {
				s.send(map[string]any{"state": "idle"})
			}
		})
	}

	go func() {
		dir, err := os.MkdirTemp("", "delta-voice-")
		if err == nil {
			var v *voice
			if v, err = startVoice(c.piper, c.voice, dir, "--sentence_silence", "0.1"); err == nil {
				if _, err = v.say(lang.hello); err == nil { // loads the voice model
					logf("voice ready")
					mo.run(v)
					return
				}
			}
		}
		logf("voice: %v", err)
		mo.fail(err)
	}()

	go func() {
		servers := []string{c.whisper}
		if c.whisperFallback != "" && c.whisperFallback != c.whisper {
			servers = append(servers, c.whisperFallback)
		}
		e, err := startEars(servers, c.whisperModel, lang.code, freePort(), c.threads, "Delta, Brickyard, Claude Code, IX, Gaia.", c.audioCtx)
		if err == nil {
			m.hearsOn = e.where
			e.languages = func() []string { return codesOf(m.languages()) }
		}
		hearing.Lock()
		if err != nil {
			notHearing = fmt.Errorf("Delta cannot hear: %v. The delta:setup skill installs what is missing.", err)
			hearing.Unlock()
			logf("ears: %v", err)
			return
		}
		notHearing = nil
		hearing.Unlock()
		line, ready := earsReady(e)
		logf("%s", line)
		m.note("ears", ready)
		e.fell = func(server, why string) {
			line, note := earsFell(server, why)
			logf("%s", line)
			m.note("ears", note)
		}
		rm.hearWith(e.hearIn)
		heard := make(chan utterance)
		go listen(e, s, &mo.busy, &muted, func(delta int) { m.earsHear("", delta) }, heard, false)
		for u := range heard {
			where := "nothing"
			if u.text != "" {
				where = m.hear(u, time.Now())
			} else {
				m.earsHear("", -1)
			}
			logf("heard %q in %d ms: %s", u.text, u.asr.Milliseconds(), where)
			if where == "nothing" || where == "ignored" || where == "dropped" || where == "local" {
				s.send(map[string]any{"state": "idle"})
			}
			mo.routed()
		}
	}()

	if err := m.serve(os.Stdin); err != nil {
		logf("stdin: %v", err)
	}
}

// homePaths fills the paths -mcp needs from -home, where setup.ps1 puts Piper, a voice and whisper.cpp, or from
// home's delta.json, where it records the user's own copies instead.
func homePaths(c *mcpConfig) {
	if c.home == "" {
		return
	}
	var saved struct {
		Piper        string `json:"piper"`
		Voice        string `json:"voice"`
		Whisper      string `json:"whisper"`
		WhisperModel string `json:"whisper_model"`
		Fallback     string `json:"whisper_fallback"` // a CPU build, for a GPU build in whisper
		WakeWord     *bool  `json:"wake_word"`
		Triage       string `json:"triage"`
		Language     string `json:"language"`
	}
	if data, err := os.ReadFile(filepath.Join(c.home, "delta.json")); err == nil {
		if err := json.Unmarshal(data, &saved); err != nil {
			fmt.Fprintln(os.Stderr, "delta: delta.json:", err)
		}
	}
	pick := func(flag *string, saved string, under ...string) {
		if *flag == "" {
			*flag = saved
		}
		if *flag == "" {
			*flag = filepath.Join(append([]string{c.home}, under...)...)
		}
	}
	if c.lang == "" {
		c.lang = saved.Language
	}
	langs, _ := languagesOf(c.lang) // runMCP reports an unknown language
	lang := langs[0]
	pick(&c.piper, saved.Piper, "piper", "piper.exe")
	pick(&c.voice, saved.Voice, "voices", lang.voice)
	pick(&c.whisper, saved.Whisper, "whisper", "whisper-server.exe")
	pick(&c.whisperModel, saved.WhisperModel, "whisper", "ggml-large-v3-turbo-q5_0.bin")
	if c.whisperFallback == "" {
		c.whisperFallback = saved.Fallback
	}
	if c.triage == "" {
		c.triage = saved.Triage
	}
	if saved.WakeWord != nil && !*saved.WakeWord {
		c.wakeOff = true
	}
}

// startScene opens Delta's window, scene.exe beside brain.exe, unless -no-scene or a window already listens on the
// scene's address. The window closes with the brain.
func startScene(c mcpConfig, logf func(string, ...any)) *scene {
	s := dialScene(c.scene)
	if c.noScene || c.scene == "" {
		return s
	}
	exe, err := os.Executable()
	if err != nil {
		return s
	}
	path := filepath.Join(filepath.Dir(exe), "scene", "scene.exe")
	_, port, _ := net.SplitHostPort(c.scene)
	if dir, err := os.UserCacheDir(); err == nil { // the window's own marker (scene/Program.cs Closed)
		s.closed = filepath.Join(dir, "delta", "scene-"+port+".closed")
	}
	var watched atomic.Bool              // dotnet watch runs on: it builds the window for a while, and restarts it after an edit itself
	var watch atomic.Pointer[os.Process] // the dotnet watch that runs
	var rewatch atomic.Bool              // set when the brain stops it, for its end to start it again
	s.launch = func() {
		cmd := exec.Command(path, "--listen", port)
		if c.sceneSource != "" { // an edit to the source changes the open window, from its next call of the edited method on
			if !watched.CompareAndSwap(false, true) {
				// dotnet watch outlives a window that crashed, waiting for an edit: stop it, and its end starts it again
				if p := watch.Load(); p != nil && c.home != "" && waitsForEdit(filepath.Join(c.home, "scene.log")) && !rewatch.Swap(true) {
					stopTree(p)
				}
				return
			}
			cmd = exec.Command("dotnet", "watch", "run", "--project", c.sceneSource, "--non-interactive", "-r", "win-x64", "--", "--listen", port)
			cmd.Dir = c.sceneSource // dotnet picks its SDK by the global.json above the folder it runs in, not above the project
		}
		hideConsole(cmd)
		var log *os.File
		if c.home != "" {
			name := filepath.Join(c.home, "scene.log")
			os.Rename(name, filepath.Join(c.home, "scene.prev.log")) // the log of a window that crashed survives its restart
			if f, err := os.Create(name); err == nil {
				log = f
				cmd.Stdout, cmd.Stderr = f, f
			}
		}
		if err := cmd.Start(); err != nil {
			logf("scene: %v", err)
			watched.Store(false)
			return
		}
		killWithMe(cmd.Process)
		if c.sceneSource != "" {
			watch.Store(cmd.Process)
		}
		logf("scene started on %s", c.scene)
		go func() {
			err := cmd.Wait()
			if log != nil {
				log.Close()
			}
			logf("scene exited: %v", err) // nil when the user closed it
			watched.Store(false)
			if rewatch.Swap(false) {
				logf("scene: dotnet watch waited on a window that exited; starting them again")
				s.launch()
				return
			}
			s.exited(err != nil)
		}()
	}
	s.wanted = true
	if conn, err := net.DialTimeout("tcp", c.scene, 200*time.Millisecond); err == nil {
		conn.Close()
		logf("a scene already listens on %s", c.scene)
		return s
	}
	s.launched = time.Now()
	s.launch()
	return s
}

// earsReady is stderr's line and the journal's ears note once Delta hears: which server hears, and why the ones
// before it did not.
func earsReady(e *ears) (line string, note map[string]any) {
	note = map[string]any{"server": e.server}
	if len(e.failed) > 0 {
		note["failed"] = strings.Join(e.failed, "; ")
	}
	return fmt.Sprintf("ears ready on %s with %s", e.addr, e.server), note
}

// earsFell is stderr's line and the journal's ears note when another server takes over.
func earsFell(server, why string) (line string, note map[string]any) {
	return fmt.Sprintf("ears: %s; %s hears now", why, server), map[string]any{"server": server, "failed": why}
}

// freePort is a loopback port nothing listens on, so that whisper-server never collides with another.
func freePort() int {
	l, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		return 8806
	}
	defer l.Close()
	return l.Addr().(*net.TCPAddr).Port
}

// mouth speaks what Claude passes to say, one call after another, each cut into sentences that Piper synthesises while
// the one before plays. The microphone is deaf while Delta speaks and for 300 ms after, so that Delta never hears
// itself.
type mouth struct {
	s       *scene
	gate    *wakeGate
	mute    bool
	queue   chan said
	record  func(event string, fields map[string]any)
	fx      func(rate int) *warm                           // a fresh effect for each say call, or nil for Piper's own voice
	lang    string                                         // the code of Delta's own language, for speakable
	langOf  func(say int) string                           // the code of the language a say call speaks, or nil for lang
	voiceIn func(code string) *voice                       // the voice of another language than the first voice's, or nil
	onClip  func(say int, text string, w wav, path string) // each sentence as it starts, for remote.go, or nil
	aloud   func(say int) bool                             // whether the computer plays a say call (remote.go), or nil
	busy    atomic.Bool                                    // the microphone's: deaf while Delta speaks or while a transcript is routed

	mu      sync.Mutex
	pending int // say calls not yet spoken to the end
	failed  error
	spoke   time.Time
}

// said is one say call: its text, its number, which the journal's say, speaking and spoken events share, what it
// cost, which Delta's window shows, and the expression Delta's face takes as it starts, if any.
type said struct {
	text string
	id   int
	cost string
	mood string
	ack  bool      // an acknowledgement, which gives way to what follows
	at   time.Time // when it was queued
}

// ackLate is how long an acknowledgement may wait for the mouth: any later, it would not come at once.
const ackLate = 1500 * time.Millisecond

// ack queues a word to say at once. The mouth drops it if something waits behind it by then, such as Claude's answer.
func (mo *mouth) ack(text string, id int) {
	select {
	case mo.queue <- said{text: text, id: id, cost: free, ack: true, at: time.Now()}:
	default:
	}
}

// unsaid says why the mouth drops what it was about to say, or "": only an acknowledgement is dropped, when something
// waits behind it or when it comes too late.
func unsaid(s said, waiting int, now time.Time) string {
	switch {
	case !s.ack:
		return ""
	case waiting > 0:
		return "something else waits to be said"
	case now.Sub(s.at) > ackLate:
		return "too late"
	}
	return ""
}

func (mo *mouth) speak(text string, id int, cost, mood string) (string, error) {
	mo.mu.Lock()
	failed := mo.failed
	mo.mu.Unlock()
	if failed != nil {
		return "", failed
	}
	select {
	case mo.queue <- said{text: text, id: id, cost: cost, mood: mood}:
	default:
		return "", errors.New("Delta already has 32 things to say: wait until it has said them")
	}
	words := len(strings.Fields(text))
	return fmt.Sprintf("%d words, about %.0f s", words, 0.5+float64(words)/2.5), nil
}

func (mo *mouth) fail(err error) {
	mo.mu.Lock()
	mo.failed = fmt.Errorf("Delta cannot speak: %v. The delta:setup skill installs what is missing.", err)
	mo.mu.Unlock()
}

func (mo *mouth) run(v *voice) {
	type clip struct {
		path, text  string
		say         int
		cost, mood  string
		first, last bool // of its say call
	}
	clips := make(chan clip, 8)
	go func() {
		for s := range mo.queue {
			if why := unsaid(s, len(mo.queue), time.Now()); why != "" {
				mo.record("unsaid", map[string]any{"say_id": s.id, "why": why})
				continue
			}
			var cut sentences
			parts := cut.feed(s.text)
			if rest := cut.flush(); rest != "" {
				parts = append(parts, rest)
			}
			parts = breathFirst(parts) // the first sound comes sooner
			mo.mu.Lock()
			mo.pending++
			mo.busy.Store(true)
			mo.mu.Unlock()
			if len(parts) == 0 {
				clips <- clip{say: s.id, cost: s.cost, mood: s.mood, first: true, last: true}
			}
			code, speaker := mo.lang, v
			if mo.langOf != nil {
				code = mo.langOf(s.id)
			}
			if mo.voiceIn != nil {
				if other := mo.voiceIn(code); other != nil {
					speaker = other
				}
			}
			for i, part := range parts {
				path, err := speaker.say(speakable(part, code))
				if err != nil {
					fmt.Fprintln(os.Stderr, "delta: voice:", err)
					path = ""
				}
				clips <- clip{path: path, text: part, say: s.id, cost: s.cost, mood: s.mood, first: i == 0, last: i == len(parts)-1}
			}
		}
	}()
	var fx *warm    // the say call's effect, which runs through all its sentences
	var mood string // the say call's expression, until a sentence carries it to the window
	aloud := true   // whether the computer plays the say call, or leaves it to the device that asked
	for c := range clips {
		if c.first {
			aloud = mo.aloud == nil || mo.aloud(c.say)
			fields := map[string]any{"say_id": c.say, "muted": mo.mute, "cost": c.cost}
			if !aloud {
				fields["on_device"] = true
			}
			mo.record("speaking", fields)
			fx, mood = nil, c.mood
		}
		if c.path != "" {
			seconds := 0.0
			w, err := readWav(c.path)
			if err == nil && mo.fx != nil {
				if fx == nil {
					fx = mo.fx(w.rate)
				}
				if w, err = warmed(c.path, w, fx, c.last); err != nil {
					fmt.Fprintln(os.Stderr, "delta: voice effect:", err)
				}
			}
			if err == nil {
				line := map[string]any{"state": "speaking", "seconds": w.seconds, "envelope": w.envelope, "cost": c.cost,
					"heard": map[string]any{"text": shorten(c.text, 400), "to": "said"}} // the caption shows each sentence as Delta says it
				if mood != "" {
					line["mood"], mood = mood, ""
				}
				mo.s.send(line)
				if mo.onClip != nil {
					mo.onClip(c.say, c.text, w, c.path)
				}
				seconds = w.seconds
			}
			switch {
			case mo.mute:
			case aloud:
				play(c.path)
			default: // the device plays it, while the microphone here stays deaf to it
				time.Sleep(time.Duration(seconds * float64(time.Second)))
			}
			os.Remove(c.path)
		}
		if c.last {
			if mood != "" {
				mo.s.send(map[string]any{"mood": mood})
			}
			mo.record("spoken", map[string]any{"say_id": c.say})
			mo.finished()
		}
	}
}

// warmed runs one sentence through its say call's effect, with the effect's tail after the call's last sentence, and
// rewrites the sentence's file for the speaker.
func warmed(path string, w wav, fx *warm, last bool) (wav, error) {
	fx.process(w.samples)
	if last {
		w.samples = append(w.samples, fx.tail()...)
	}
	if err := writeWav(path, w.rate, w.samples); err != nil {
		return wav{}, err
	}
	w.seconds = float64(len(w.samples)) / float64(w.rate)
	w.envelope = envelope(w.samples, w.rate/50)
	return w, nil
}

// finished is the end of one say call. When nothing else waits, Delta goes idle, and after the room's echo the
// microphone listens again, the conversation open for the wake gate's window.
func (mo *mouth) finished() {
	mo.mu.Lock()
	mo.pending--
	quiet := mo.pending == 0
	mo.mu.Unlock()
	if !quiet {
		return
	}
	mo.s.send(map[string]any{"state": "idle"})
	time.Sleep(300 * time.Millisecond)
	mo.mu.Lock()
	if mo.pending == 0 {
		mo.busy.Store(false)
	}
	mo.spoke = time.Now()
	mo.mu.Unlock()
	mo.gate.open(time.Now())
}

// quiet says whether Delta has nothing left to say.
func (mo *mouth) quiet() bool {
	mo.mu.Lock()
	defer mo.mu.Unlock()
	return mo.pending == 0
}

// routed is the end of one transcript's routing: the microphone listens again, unless Delta is speaking.
func (mo *mouth) routed() {
	mo.mu.Lock()
	if mo.pending == 0 {
		mo.busy.Store(false)
	}
	mo.mu.Unlock()
}

func (mo *mouth) spokeSince(t time.Time) bool {
	mo.mu.Lock()
	defer mo.mu.Unlock()
	return mo.pending > 0 || mo.spoke.After(t)
}

// otherVoices returns the voice of a language other than first, the language of the voice Delta starts with, started
// at its first sentence from the Piper voice setup.ps1 installs for it beside the first. It returns nil for first, and
// for a language whose voice is missing, which Delta then says with its first voice, as the journal tells once.
func otherVoices(c mcpConfig, first string, logf func(string, ...any), note func(string, map[string]any)) func(code string) *voice {
	var mu sync.Mutex
	voices := map[string]*voice{}
	return func(code string) *voice {
		mu.Lock()
		defer mu.Unlock()
		if v, tried := voices[code]; tried || code == first {
			return v
		}
		voices[code] = nil
		l, known := languages[code]
		if !known {
			return nil
		}
		model := filepath.Join(filepath.Dir(c.voice), l.voice)
		dir, err := os.MkdirTemp("", "delta-voice-")
		var v *voice
		if _, err = os.Stat(model); err == nil {
			if v, err = startVoice(c.piper, model, dir, "--sentence_silence", "0.1"); err == nil {
				_, err = v.say(l.hello) // loads the voice model
			}
		}
		if err != nil {
			logf("voice for %s: %v; Delta says it with its first voice", code, err)
			note("voice", map[string]any{"lang": code, "missing": filepath.Base(model)})
			return nil
		}
		voices[code] = v
		return v
	}
}

// saveLanguage writes the language setting into home's delta.json, keeping the rest as it is, so that the next brain
// hears and speaks as the window last asked.
func saveLanguage(home, setting string) error {
	path := filepath.Join(home, "delta.json")
	saved := map[string]any{}
	if data, err := os.ReadFile(path); err == nil {
		if err := json.Unmarshal(data, &saved); err != nil {
			return err
		}
	}
	saved["language"] = setting
	data, err := json.MarshalIndent(saved, "", "  ")
	if err != nil {
		return err
	}
	return os.WriteFile(path, append(data, '\n'), 0o644)
}
