"""The end-to-end tests of CopyFixPaste for Linux. Started by run.sh, inside a GNOME session without a screen."""

import http.server
import json
import os
import pathlib
import signal
import subprocess
import sys
import threading
import time

import gi

gi.require_version("Atspi", "2.0")
from gi.repository import Atspi, Gio, GLib  # noqa: E402

REPOSITORY = pathlib.Path(os.environ["REPOSITORY"])
LOGS = pathlib.Path(os.environ["LOGS"])
HOME = pathlib.Path(os.environ["HOME"])
DATA = HOME / ".local/share/CopyFixPaste"
PROGRAM = REPOSITORY / "Linux/bin/Debug/net10.0/copyfixpaste"

# Linux key codes: positions on the keyboard.
CTRL, SHIFT, ALT, END = 29, 42, 56, 107
A, S, C, V, F = 30, 31, 46, 47, 33
REWRITE_SELECTION = (CTRL, SHIFT, ALT, F)
REWRITE_CLIPBOARD = (CTRL, SHIFT, ALT, V)


def wait_for(what, condition, timeout=10.0):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        result = condition()
        if result:
            return result
        time.sleep(0.05)
    raise AssertionError(f"timed out waiting for {what}")


class Desktop:
    """Presses keys like a person at the keyboard, and works the controls of windows."""

    MUTTER = "org.gnome.Mutter.RemoteDesktop"

    def __init__(self):
        self.bus = Gio.bus_get_sync(Gio.BusType.SESSION)
        wait_for("GNOME Shell", self._shell_is_up, 30)
        self.session = self._call(self.MUTTER, "/org/gnome/Mutter/RemoteDesktop", self.MUTTER, "CreateSession")[0]
        self._call(self.MUTTER, self.session, self.MUTTER + ".Session", "Start")
        # A new session starts in the overview, where no window has the keyboard.
        self._call("org.gnome.Shell", "/org/gnome/Shell", "org.freedesktop.DBus.Properties", "Set",
                   GLib.Variant("(ssv)", ("org.gnome.Shell", "OverviewActive", GLib.Variant("b", False))))
        time.sleep(1)

    def _call(self, service, path, interface, member, arguments=None):
        return self.bus.call_sync(service, path, interface, member, arguments, None, 0, 10000, None).unpack()

    def _shell_is_up(self):
        try:
            return self._call("org.gnome.Shell", "/org/gnome/Shell", "org.freedesktop.DBus.Properties", "Get",
                              GLib.Variant("(ss)", ("org.gnome.Shell", "ShellVersion")))
        except GLib.Error:
            return None

    def _key(self, code, down):
        self._call(self.MUTTER, self.session, self.MUTTER + ".Session", "NotifyKeyboardKeycode", GLib.Variant("(ub)", (code, down)))

    def press(self, *codes, hold=0.03):
        for code in codes:
            self._key(code, True)
            time.sleep(0.01)
        time.sleep(hold)
        for code in reversed(codes):
            self._key(code, False)
            time.sleep(0.01)
        time.sleep(0.05)

    # ---- Controls, through the accessibility interface

    @staticmethod
    def _children(node):
        try:
            return [child for i in range(node.get_child_count()) if (child := node.get_child_at_index(i))]
        except GLib.Error:
            return []  # the window just closed

    def _walk(self, node, depth=0):
        yield node
        if depth < 30:
            for child in self._children(node):
                yield from self._walk(child, depth + 1)

    def windows(self):
        """All windows except the shell's own parts."""
        found = []
        for app in self._children(Atspi.get_desktop(0)):
            if app.get_name() != "gnome-shell":
                found += [w for w in self._children(app) if w.get_role_name() in ("frame", "dialog", "window")]
        return found

    def window(self, title, timeout=10.0):
        return wait_for(f"the window '{title}'", lambda: next((w for w in self.windows() if title in (w.get_name() or "")), None), timeout)

    def control(self, root, role, name, timeout=5.0):
        def find():
            try:
                for node in self._walk(root):
                    if node.get_role_name() == role and name in (node.get_name() or "") and node.get_action_iface() and node.get_n_actions() > 0:
                        return node
            except GLib.Error:
                return None
            return None
        return wait_for(f"{role} '{name}'", find, timeout)

    @staticmethod
    def click(control):
        control.do_action(0)

    def switch_on(self, control):
        def is_on():
            control.clear_cache_single()
            return control.get_state_set().contains(Atspi.StateType.CHECKED)
        if not is_on():
            self.click(control)
            wait_for("the switch to turn on", is_on, 3)

    def _point_at(self, node):
        """Moves the mouse: into the top left corner, then from there to the middle of the control."""
        box = node.get_extents(Atspi.CoordType.SCREEN)
        for x, y in ((-5000, -5000), (box.x + box.width / 2, box.y + box.height / 2)):
            self._call(self.MUTTER, self.session, self.MUTTER + ".Session", "NotifyPointerMotionRelative", GLib.Variant("(dd)", (x, y)))
            time.sleep(0.1)

    def click_in_notification(self, title, button):
        """GNOME shows the buttons of a notification once the mouse is over it."""
        shell = next(app for app in self._children(Atspi.get_desktop(0)) if app.get_name() == "gnome-shell")

        def visible(name):
            for node in self._walk(shell):
                if node.get_name() == name and node.get_component_iface() and node.get_extents(Atspi.CoordType.SCREEN).width > 0:
                    return node
            return None
        self._point_at(wait_for(f"the notification '{title}'", lambda: visible(title), 5))
        target = wait_for(f"its button '{button}'", lambda: visible(button), 5)
        time.sleep(0.5)  # it is still growing
        self._point_at(target)
        for down in (True, False):
            self._call(self.MUTTER, self.session, self.MUTTER + ".Session", "NotifyPointerButton", GLib.Variant("(ib)", (272, down)))
            time.sleep(0.05)

    def lock_and_unlock(self):
        def saver(member, arguments=None):
            return self._call("org.gnome.ScreenSaver", "/org/gnome/ScreenSaver", "org.gnome.ScreenSaver", member, arguments)
        saver("Lock")
        wait_for("the lock", lambda: saver("GetActive")[0])
        time.sleep(2)
        saver("SetActive", GLib.Variant("(b)", (False,)))
        wait_for("the unlock", lambda: not saver("GetActive")[0])
        time.sleep(2)

    def describe(self):
        """What is on the screen, for a failed test, with the desktop's own panels and notifications."""
        lines = []
        for app in self._children(Atspi.get_desktop(0)):
            for node in self._walk(app):
                try:
                    if node.get_name() and node.get_state_set().contains(Atspi.StateType.SHOWING):
                        lines.append(f"{node.get_role_name()}: {node.get_name()}")
                except GLib.Error:
                    pass
        return "\n".join(lines)


class Model:
    """Stands in for a local AI server: answers with the text in capitals."""

    def __init__(self):
        self.requests = []
        self.delay = 0.0
        model = self

        class Handler(http.server.BaseHTTPRequestHandler):
            def _answer(self, status, body):
                data = json.dumps(body).encode()
                self.send_response(status)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)

            def _body(self):
                if "Content-Length" in self.headers:
                    return self.rfile.read(int(self.headers["Content-Length"]))
                body = b""
                while size := int(self.rfile.readline(), 16):  # .NET sends JSON in chunks
                    body += self.rfile.read(size)
                    self.rfile.readline()
                self.rfile.readline()
                return body

            def do_GET(self):
                if self.path == "/v1/models":
                    self._answer(200, {"data": [{"id": "test-model", "max_model_len": 1000000}]})
                else:
                    self._answer(404, {})

            def do_POST(self):
                request = json.loads(self._body())
                if self.path != "/v1/chat/completions":
                    self._answer(404, {})
                    return
                text = request["messages"][-1]["content"].removeprefix("<text>\n").removesuffix("\n</text>")
                model.requests.append(text)
                time.sleep(model.delay)
                try:
                    self._answer(200, {"choices": [{"message": {"content": text.upper()}, "finish_reason": "stop"}]})
                except (BrokenPipeError, ConnectionResetError):
                    pass  # cancelled

            def log_message(self, *_):
                pass

        self.server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.url = f"http://127.0.0.1:{self.server.server_port}"
        threading.Thread(target=self.server.serve_forever, daemon=True).start()


class App:
    """The running CopyFixPaste."""

    def __init__(self, model, provider="Ollama", environment=None, **capture):
        DATA.mkdir(parents=True, exist_ok=True)
        settings = {"ConfigVersion": 3, "Providers": {"Default": provider, "Local": {"Url": model.url}}, "Capture": capture}
        (DATA / "CopyFixPaste.settings.jsonc").write_text(json.dumps(settings))
        self.output = LOGS / "app.log"
        self.start = len(self.output.read_text()) if self.output.exists() else 0
        with self.output.open("a") as log:
            self.process = subprocess.Popen([PROGRAM], stdout=log, stderr=subprocess.STDOUT, env=os.environ | (environment or {}))

    def text(self):
        return self.output.read_text()[self.start:]

    def wait_for(self, text, timeout=10.0, after=0):
        def check():
            ended = self.process.poll() is not None
            if text in self.text()[after:]:
                return True
            if ended:
                raise AssertionError(f"the app ended with {self.process.returncode}")
            return False
        wait_for(f"the app to print '{text}'", check, timeout)

    def stop(self):
        self.process.send_signal(signal.SIGTERM)
        assert self.process.wait(10) == 0, f"exit code {self.process.returncode}"


class Editor:
    """Ubuntu's text editor with a file."""

    def __init__(self, desktop, name, content):
        self.desktop = desktop
        self.file = HOME / name
        self.file.write_text(content)
        self.process = subprocess.Popen(["gnome-text-editor", "--standalone", str(self.file)],
                                        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        desktop.window(name, 20)
        time.sleep(1)  # GNOME gives it the keyboard, but the accessibility interface doesn't report that

    def saved(self):
        self.desktop.press(CTRL, S)
        time.sleep(0.5)
        return self.file.read_text().strip()

    def close(self):
        self.process.terminate()
        self.process.wait(10)


class Tests:
    """They run in this order, on one desktop, as a user would go through them."""

    def __init__(self):
        self.desktop = Desktop()
        self.model = Model()
        self.app = None
        self.editor = None

    def test_the_first_start_asks_for_permission_and_shortcuts(self):
        self.app = App(self.model)
        dialog = self.desktop.window("Remote Desktop")
        self.desktop.switch_on(self.desktop.control(dialog, "switch", "Allow Remote Interaction"))
        self.desktop.switch_on(self.desktop.control(dialog, "switch", "Allow Clipboard Access"))
        self.desktop.click(self.desktop.control(dialog, "button", "Share"))
        self.app.wait_for("Asking the desktop for the shortcuts")
        dialog = self.desktop.window("Shortcuts")
        self.desktop.click(self.desktop.control(dialog, "button", "Add"))
        self.app.wait_for("Ready.")
        token = DATA / "CopyFixPaste.linux-permission"
        assert token.stat().st_mode & 0o777 == 0o600, "others can read the saved permission"

    def test_the_selection_is_replaced(self):
        self._open("letter.txt", "Grüße aus the editor, 1 < 2 & 3 €")
        self._rewrite_all()
        self._expect("GRÜSSE AUS THE EDITOR, 1 < 2 & 3 €")

    def test_a_restart_needs_no_dialog_and_a_long_text_is_replaced_completely(self):
        text = "\n".join(f"line {i} with some words äöü" for i in range(6000))
        self._restart(CharacterLimit=1000000)
        self._open("long.txt", text)
        self._rewrite_all(timeout=20)
        self._expect(text.upper())

    def test_without_a_selection_nothing_is_sent(self):
        self._open("nothing.txt", "keep this")
        sent = len(self.model.requests)
        self.desktop.press(CTRL, END)
        self._shortcut(REWRITE_SELECTION, "The app copied nothing")
        assert len(self.model.requests) == sent, "a text was sent"
        self._expect("keep this")

    def test_the_clipboard_is_rewritten_without_pasting(self):
        self._open("clipboard.txt", "only copied")
        self.desktop.press(CTRL, A)
        self.desktop.press(CTRL, C)
        self._shortcut(REWRITE_CLIPBOARD, "Result copied")
        self._expect("only copied")
        self.desktop.press(CTRL, A)
        self.desktop.press(CTRL, V)
        self._expect("ONLY COPIED")

    def test_a_copy_while_waiting_is_not_overwritten(self):
        self._open("waiting.txt", "first text")
        mark = self._start_slow_rewrite()
        self.desktop.press(CTRL, A)
        self.desktop.press(CTRL, C)
        self.app.wait_for("The clipboard changed while waiting", after=mark)
        self._expect("first text")

    def test_a_second_shortcut_replaces_the_first(self):
        self._open("twice.txt", "pressed twice")
        mark = self._start_slow_rewrite()
        self.model.delay = 0
        self.desktop.press(*REWRITE_SELECTION)
        self.app.wait_for("Rewritten", after=mark)
        time.sleep(2.5)
        assert self.app.text()[mark:].count("Rewritten") == 1, "both rewrites reported a result"
        self._expect("PRESSED TWICE")

    def test_the_insert_keystrokes_work_too(self):
        self._restart(CopyKeystroke="Ctrl+Insert")
        self._open("insert.txt", "with insert")
        self._rewrite_all()
        self._expect("WITH INSERT")

    def test_cancel_in_the_notification_stops_the_rewrite(self):
        self._restart()
        self._open("cancel.txt", "stay as you are")
        mark = self._start_slow_rewrite(6)
        self.desktop.click_in_notification("Rewriting…", "Cancel")
        self.app.wait_for("Cancelled", after=mark)
        self._expect("stay as you are")

    def test_a_discarded_result_can_still_be_copied(self):
        self._open("last.txt", "late result")
        mark = self._start_slow_rewrite()
        self.desktop.press(CTRL, A)
        self.desktop.press(CTRL, C)
        self.app.wait_for("Copy last result", after=mark)
        self.desktop.click_in_notification("Result not copied", "Copy last result")
        self.app.wait_for("Result copied", after=mark)
        self.desktop.press(CTRL, A)
        self.desktop.press(CTRL, V)
        self._expect("LATE RESULT")

    def test_a_question_is_answered_in_the_notification(self):
        self._restart(CharacterLimit=10)
        self._open("question.txt", "longer than the limit")
        sent = len(self.model.requests)
        self.desktop.press(CTRL, A)
        self._shortcut(REWRITE_SELECTION, "Send a long text?")
        assert len(self.model.requests) == sent, "the text was sent without an answer"
        mark = len(self.app.text())
        self.desktop.click_in_notification("Send a long text?", "Send")
        self.app.wait_for("Rewritten", after=mark)
        self._expect("LONGER THAN THE LIMIT")

    def test_text_copied_before_the_start_can_be_rewritten(self):
        self._open("before.txt", "copied before")
        self.desktop.press(CTRL, A)
        self.desktop.press(CTRL, C)
        self._restart()
        self._shortcut(REWRITE_CLIPBOARD, "Result copied")
        assert self.model.requests[-1] == "copied before"

    def test_after_the_screen_was_locked_the_shortcut_still_works(self):
        self._open("locked.txt", "before the lock")
        self.desktop.lock_and_unlock()
        self._rewrite_all()
        self._expect("BEFORE THE LOCK")

    def test_a_key_is_saved_found_and_deleted(self):
        # The daemon makes the keyring that a normal login would have made.
        subprocess.run(["gnome-keyring-daemon", "--replace", "--unlock", "--components=secrets"], input="test", text=True,
                       stdout=subprocess.DEVNULL, check=True, timeout=10)
        self._key("--set-key", "Saved", "not-a-real-key")
        # A proxy that goes nowhere, so that nothing leaves this computer.
        self._restart(provider="Gemini", environment={"https_proxy": "http://127.0.0.1:9"})
        self._open("key.txt", "some text")
        self.desktop.press(CTRL, A)
        self._shortcut(REWRITE_SELECTION, "Can't reach the provider", 30)
        self._key("--delete-key", "No key is saved")
        self.desktop.press(CTRL, A)
        self._shortcut(REWRITE_SELECTION, "No API key saved")

    def test_a_second_copy_of_the_app_ends_at_once(self):
        result = subprocess.run([PROGRAM], capture_output=True, text=True, timeout=10)
        assert result.returncode == 1 and "already running" in result.stderr, result

    # ---- Helpers

    def _open(self, name, content):
        if self.editor:
            self.editor.close()
        self.editor = Editor(self.desktop, name, content)

    def _shortcut(self, keys, expected, timeout=10.0):
        mark = len(self.app.text())
        self.desktop.press(*keys)
        self.app.wait_for(expected, timeout, after=mark)

    def _rewrite_all(self, timeout=10.0):
        self.desktop.press(CTRL, A)
        self._shortcut(REWRITE_SELECTION, "Rewritten", timeout)

    @staticmethod
    def _key(option, expected, secret=""):
        result = subprocess.run([PROGRAM, option, "gemini"], input=secret + "\n", capture_output=True, text=True, timeout=20)
        assert result.returncode == 0 and expected in result.stdout, result

    def _start_slow_rewrite(self, seconds=2):
        """Returns once the model has the text, and where the app's output stood before."""
        self.model.delay = seconds
        mark = len(self.app.text())
        sent = len(self.model.requests)
        self.desktop.press(CTRL, A)
        self.desktop.press(*REWRITE_SELECTION)
        wait_for("the request", lambda: len(self.model.requests) > sent)
        return mark

    def _expect(self, content):
        for _ in range(8):  # the editor needs a moment to insert a long text
            actual = self.editor.saved()
            if actual == content:
                return
        raise AssertionError(f"the editor holds {len(actual)} characters: {actual[:200]!r}")

    def _restart(self, **settings):
        """The saved permission and shortcuts must do without a dialog: nobody answers one here."""
        self.app.stop()
        self.app = App(self.model, **settings)
        self.app.wait_for("Ready.")

    def run(self):
        failed = 0
        names = [name for name in type(self).__dict__ if name.startswith("test_")]
        for name in names:
            start = time.monotonic()
            title = name[5:].replace("_", " ")
            self.model.delay = 0
            try:
                getattr(self, name)()
                print(f"  ok      {title} ({time.monotonic() - start:.1f} s)", flush=True)
            except Exception as error:  # every failure is reported, and the next test runs
                failed += 1
                print(f"  FAILED  {title}: {type(error).__name__}: {error}", flush=True)
                with (LOGS / "failures.log").open("a") as log:
                    log.write(f"==== {title}: {error}\n---- app\n{self.app.text() if self.app else ''}---- screen\n{self.desktop.describe()}\n")
        for part in (self.editor, self.app):
            if part and part.process.poll() is None:
                part.process.terminate()
        print(f"{len(names) - failed} of {len(names)} passed")
        return 1 if failed else 0


sys.exit(Tests().run())
