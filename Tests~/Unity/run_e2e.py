#!/usr/bin/env python3
"""End-to-end test: two real Unity editors, two projects, one session.

usage: run_e2e.py <path to Unity executable> <empty work folder> [port] [--gui] [--play=off|on]

--gui opens real editor windows (macOS only), which also catches modal dialogs.
--play=off or --play=on runs only the Play mode section, without or with Unity's reloads on entering it.

Set JAMROOM_LIBRARY to the Library folder of an earlier run with the same Unity version to skip the slow first import.
"""
import os, re, shutil, subprocess, sys, time

gui = "--gui" in sys.argv
if gui: sys.argv.remove("--gui")
only_play = [x for x in sys.argv if x.startswith("--play=")]
for x in only_play: sys.argv.remove(x)
unity, work, port = sys.argv[1], os.path.abspath(sys.argv[2]), sys.argv[3] if len(sys.argv) > 3 else "47911"
package = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
failures = []


class Editor:
    def __init__(self, name):
        self.name, self.root, self.dir = name, os.path.join(work, name), os.path.join(work, name + "-ctl")
        os.makedirs(os.path.join(self.root, "Assets")); os.makedirs(os.path.join(self.root, "Packages")); os.makedirs(self.dir)
        with open(os.path.join(self.root, "Packages/manifest.json"), "w") as f:
            f.write('{"dependencies":{"com.unity.modules.physics":"1.0.0","com.unity.modules.audio":"1.0.0","com.unity.modules.jsonserialize":"1.0.0","com.unity.modules.imgui":"1.0.0"}}')
        library = os.environ.get("JAMROOM_LIBRARY")
        if library: shutil.copytree(library, os.path.join(self.root, "Library"), symlinks=True, ignore=shutil.ignore_patterns("Jamroom", "*.lock", "SceneBackups"))
        dest = os.path.join(self.root, "Packages/com.maipaengine.jamroom")
        shutil.copytree(package, dest, ignore=shutil.ignore_patterns("*~", ".git"))
        shutil.copy(os.path.join(package, "Tests~/Unity/E2EDriver.cs"), os.path.join(dest, "Editor"))
        self.log = os.path.join(work, name + ".log")
        if gui:
            # Without this first run, Unity asks which version the project was made with.
            subprocess.run([unity, "-batchmode", "-nographics", "-quit", "-projectPath", self.root, "-logFile", self.log + ".setup"])
            command = ["open", "-g", "-n", "-W", "-a", unity.split("/Contents/")[0], "--env", "JAMROOM_E2E=" + self.dir, "--args"]
        else: command = [unity, "-batchmode", "-nographics"]
        self.process = subprocess.Popen(command + ["-projectPath", self.root, "-logFile", self.log], env=dict(os.environ, JAMROOM_E2E=self.dir))

    def run(self, *command, timeout=120):
        out, tmp = os.path.join(self.dir, "out"), os.path.join(self.dir, "cmd.tmp")
        if os.path.exists(out): os.remove(out)
        with open(tmp, "w") as f: f.write("\n".join(command))
        os.rename(tmp, os.path.join(self.dir, "cmd"))
        end = time.time() + timeout
        while time.time() < end:
            if os.path.exists(out):
                with open(out) as f: text = f.read()
                if text.startswith("ok "): return text[3:]
                raise Exception(f"{self.name} {command}: {text[:1500]}")
            if self.process.poll() is not None: raise Exception(f"{self.name} exited, see {self.log}")
            time.sleep(0.02)
        raise Exception(f"{self.name} did not answer {command}, see {self.log}")

    def path(self, p): return os.path.join(self.root, p)
    def write(self, p, text):
        os.makedirs(os.path.dirname(self.path(p)), exist_ok=True)
        with open(self.path(p), "w") as f: f.write(text)
    def read(self, p):
        try:
            with open(self.path(p)) as f: return f.read()
        except FileNotFoundError: return None


def until(condition, timeout=60):
    end = time.time() + timeout
    while time.time() < end:
        if condition(): return True
        time.sleep(0.15)
    return False


def check(what, ok):
    print(("  ok    " if ok else "  FAIL  ") + what, flush=True)
    if not ok: failures.append(what)
    return ok


class TooManyFailures(Exception): pass


def same(what, timeout=10):
    start = time.time()
    ok = until(lambda: a.run("dump") == b.run("dump"), timeout)
    if not check(f"{what} ({time.time() - start:.1f} s)", ok):
        x, y = a.run("dump").split("\n"), b.run("dump").split("\n")
        for l in [l for l in x if l not in y][:4]: print("     only host :", l[:200])
        for l in [l for l in y if l not in x][:4]: print("     only guest:", l[:200])
        if len(failures) >= 3: raise TooManyFailures()


def idle(e):
    s = e.run("status")
    return s.startswith("Online wants=0 sends=0 ready=True")


class Done(Exception): pass


def playtests(reloads=("off", "on")):
    """What the game does to the scene must stay in the game, with and without Unity's reloads on entering Play mode."""
    a.run("cube", "Enemy"); a.run("cube", "Door"); same("objects for the playtest")
    for reload in reloads:
        print(f"Playtests, reload {reload}")
        for e in (a, b): e.run("play-reload", reload)
        until(lambda: idle(a) and idle(b))
        for player, friend, who in ((a, b, "host"), (b, a, "guest")):
            before = friend.run("dump")
            for round in range(3):
                player.run("play"); until(lambda: player.run("playing") == "True")
                player.run("spawning"); player.run("silent-destroy", "Enemy"); player.run("silent-pos", "Door", "0", "50", "0")
                time.sleep(0.3 + 0.35 * round) # Stop at different moments of Jamroom's own timers.
                player.run("stop"); until(lambda: player.run("playing") == "False")
                time.sleep(1.2); until(lambda: idle(a) and idle(b))
            check(f"{who}: spawned objects are not shared", "Blood" not in friend.run("dump"))
            check(f"{who}: spawned objects are gone after the playtest", "Blood" not in player.run("dump"))
            check(f"{who}: friend's scene is untouched", friend.run("dump") == before)
            same(f"{who}: scenes equal after three playtests")
        player.run("play"); until(lambda: player.run("playing") == "True"); player.run("silent-cube", "Blood")
        friend.run("pos", "Door", "3", "3", "3"); friend.run("cube", "Meanwhile" + reload); time.sleep(1)
        player.run("stop"); until(lambda: player.run("playing") == "False")
        until(lambda: idle(a) and idle(b)); same("friend's edits during a playtest arrive afterwards", 30)
        check("and nothing else does", "Blood" not in a.run("dump") + b.run("dump") and "Meanwhile" + reload in player.run("dump"))
        player.run("pos", "Door", "0", "0", "0"); same("live edits still work")


a, b = Editor("host"), Editor("guest")
try:
    a.run("status", timeout=240); b.run("status", timeout=240)
    a.run("new-scene", "Assets/Main.unity")
    a.write("Assets/Plugins/CoolPlugin/Runtime/Cool.cs", 'using UnityEngine;\npublic class Cool : MonoBehaviour { public int power; public string[] tags; public Transform target; [SerializeReference] public object any; }\n')
    a.write("Assets/Plugins/CoolPlugin/Editor/CoolEditor.cs", 'using UnityEditor;\n[CustomEditor(typeof(Cool))] public class CoolEditor : Editor { }\n')
    a.run("refresh"); time.sleep(1)
    check("host compiles its plugin", until(lambda: a.run("has-type", "Cool") == "True", 60))
    b.write("Assets/GuestOnly.txt", "mine")
    code = a.run("host", port)
    b.run("join", code)
    check("guest gets the plugin and compiles it", until(lambda: b.run("has-type", "Cool") == "True", 120))
    check("plugin editor script and GUIDs match", b.read("Assets/Plugins/CoolPlugin/Editor/CoolEditor.cs.meta") == a.read("Assets/Plugins/CoolPlugin/Editor/CoolEditor.cs.meta") is not None)
    check("guest-only file is set aside, not lost", b.read("Assets/GuestOnly.txt") is None and any("GuestOnly.txt" in f for _, _, f in os.walk(b.path("Library/Jamroom/Conflicts"))))
    b.run("open", "Assets/Main.unity")
    check("both are idle", until(lambda: idle(a) and idle(b), 60) or print(a.run("status"), "|", b.run("status")))
    same("scenes start equal")

    if only_play:
        playtests([only_play[0][7:]])
        raise Done()
    if gui: a.run("window")
    print("Live edits, nothing saved")
    a.run("cube", "Box"); same("new object appears")
    a.run("pos", "Box", "1", "2", "3"); same("moving it")
    b.run("pos", "Box", "4", "2.5", "3"); same("guest moves it back")
    b.run("rename", "Box", "Crate"); same("renaming")
    a.run("cube", "Child"); a.run("parent", "Child", "Crate"); same("parenting")
    b.run("add", "Crate", "Rigidbody"); same("adding a component")
    b.run("add", "Crate", "Cool"); same("adding a plugin component")
    a.run("set", "Crate", "Cool", "power", "42"); a.run("set", "Crate", "Cool", "tags.Array.size", "2"); a.run("set", "Crate", "Cool", "tags.Array.data[1]", "héllo")
    a.run("set", "Crate", "Cool", "target", "Child"); same("plugin fields, arrays and scene references")
    a.run("remove", "Crate", "Rigidbody"); same("removing a component")
    b.run("destroy", "Crate"); same("deleting a parent"); check("it is gone", "Crate" not in a.run("dump"))
    b.run("undo"); same("undoing the deletion"); check("it is back with its child", "Child" in a.run("dump") and "42" in a.run("dump"))
    b.run("order", "Crate", "0"); same("reordering")
    a.run("silent-cube", "Silent"); same("object made by a script without undo"); b.run("silent-destroy", "Silent"); same("and destroyed that way")
    a.run("undo"); a.run("order", "Crate", "1"); same("undo and reorder again")
    for i in range(4): b.run("cube", f"B{i}"); a.run("cube", f"A{i}")
    b.run("cube", "Temp"); a.run("cube", "Temp2"); same("both create at once")
    a.run("pos", "Crate", "7", "7", "7"); b.run("set", "Crate", "Cool", "power", "43"); same("both edit one object")
    for i in range(5):
        a.run("pos", "Crate", str(i), "0", "0"); b.run("pos", "Crate", "0", str(i), "0")
    same("both fight over one position")

    print("Assets")
    a.run("material", "Assets/Red.mat")
    until(lambda: b.read("Assets/Red.mat") is not None)
    a.run("set", "Crate", "MeshRenderer", "m_Materials.Array.data[0]", "Assets/Red.mat"); same("assigning a new material")
    a.run("color", "Assets/Red.mat", "0.25"); check("material color changes without saving", until(lambda: b.run("get-color", "Assets/Red.mat") == "0.25"))
    b.run("prefab", "Crate", "Assets/Crate.prefab"); b.run("spawn", "Assets/Crate.prefab", "Spawned"); same("prefab made and placed right away")
    check("it is a real prefab instance", a.run("is-prefab", "Spawned") == "True")

    print("Saving")
    a.run("select", "Child"); check("friend's selection is visible", until(lambda: b.run("friend-selection") == "Child"))
    if gui:
        time.sleep(1)
        try: a.run("shot", os.path.join(work, "window.png"))
        except Exception as x: print("  no screenshot:", str(x)[:200])
    b.run("save")
    check("saved scene file is identical", until(lambda: a.read("Assets/Main.unity") == b.read("Assets/Main.unity") and "Spawned" in a.read("Assets/Main.unity") and idle(a) and idle(b)))
    same("scenes equal after a save"); check("selection is kept", a.run("selected") == "Child")
    b.run("pos", "Crate", "9", "9", "9"); same("host sees edits after the reload")
    a.run("pos", "Temp", "8", "8", "8"); same("guest, who saved, sees edits too")
    for i in range(8):
        a.run("cube", f"Race{i}"); (a if i % 2 else b).run("save"); (b if i % 2 else a).run("pos", "Crate", str(i), "1", "4")
    until(lambda: idle(a) and idle(b)); same("saving while friends create and move things, 8 rounds")
    check("nothing is lost or duplicated", until(lambda: all(e.run("dump").count(f"/GameObject Race{i} ") == 1 for e in (a, b) for i in range(8)), 5))
    a.run("cube", "Late"); a.run("save"); b.run("pos", "Crate", "3", "1", "4")
    until(lambda: idle(a) and idle(b)); same("editing while a friend saves")

    print("Scripts, reloads and Play mode")
    a.run("cube", "Unsaved")
    b.write("Assets/Fresh.cs", "using UnityEngine; public class Fresh : MonoBehaviour { public float speed = 3; }")
    b.run("refresh"); time.sleep(1)
    check("guest compiles a new script", until(lambda: b.run("has-type", "Fresh") == "True", 60))
    b.run("add", "Unsaved", "Fresh"); b.run("set", "Unsaved", "Fresh", "speed", "5.5")
    check("script reaches the host", until(lambda: a.run("has-type", "Fresh") == "True", 60))
    until(lambda: idle(a) and idle(b), 60); same("component of a brand-new script, on an unsaved object", 60)
    a.run("pos", "Unsaved", "5", "5", "5"); same("live edits work after reloads")
    a.run("play"); check("host enters Play mode", until(lambda: a.run("playing") == "True"))
    b.run("pos", "Unsaved", "6", "6", "6"); time.sleep(1); a.run("stop"); until(lambda: a.run("playing") == "False")
    until(lambda: idle(a) and idle(b), 60); same("edits made during Play mode arrive afterwards", 60)
    a.run("pos", "Unsaved", "1", "1", "1"); same("and it keeps working")

    playtests()

    print("Working apart")
    b.run("leave"); a.run("pos", "Crate", "-1", "-2", "-3"); a.run("cube", "WhileAway"); b.write("Assets/Away.txt", "offline")
    b.run("refresh"); b.run("cube", "Stray"); b.run("join", code); until(lambda: idle(a) and idle(b), 60)
    same("rejoining catches up on unsaved edits"); check("offline file is shared", until(lambda: a.read("Assets/Away.txt") == "offline"))
    check("scene edited outside the session is backed up", "Stray" not in b.run("dump") and any("Main.unity" in f for _, _, f in os.walk(b.path("Library/Jamroom/Conflicts"))))
    a.run("save"); until(lambda: idle(a) and idle(b)); same("final save")
    check("final scene files are identical", until(lambda: a.read("Assets/Main.unity") == b.read("Assets/Main.unity")))
except Done: pass
except TooManyFailures: print("Stopping early")
finally:
    for e in (a, b):
        try: e.run("quit", timeout=5)
        except Exception as x: print(x)
        try: e.process.wait(30)
        except Exception:
            e.process.kill()
            subprocess.run(["pkill", "-f", e.log]) # With --gui the process above is only "open".
        with open(e.log, errors="replace") as f: log = f.read()
        for l in sorted(set(re.findall(r"^.*(?:error CS\d+|warning CS\d+.*jamroom|Jamroom could not|Exception: ).*$", log, re.M)))[:12]: print(f"  {e.name} log: {l[:300]}")
print("All passed" if not failures else f"{len(failures)} FAILED")
sys.exit(1 if failures else 0)
