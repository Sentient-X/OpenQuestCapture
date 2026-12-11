#!/usr/bin/env python3
"""Every Java interface OQC implements in C# (an AndroidJavaProxy) has a C# method for each of its
methods, by name and parameter types, in the AARs (or android.jar) that ship.

Java calls an AndroidJavaProxy by method name and argument types; one the C# class lacks throws
"No such proxy method" on the caller's thread and the call is lost. No compiler sees it. Build 130
shipped sx-companion-release.aar from sx 9167ed1152 (sx #4505), whose CompanionHeadset$Listener
declares onError(String, String, int); CompanionLink.Listener kept onError(string, string), so
every headset-side companion error threw (Rig 15, build 132) and REJECTED, Bluetooth-off,
permission and not-paired never reached Companion.OnError, through builds 130 to 133. Against
build 133's sources this check prints
  MISSING io.sentientx.sx.companion.CompanionHeadset$Listener.onError(string, string, int)
    [(Ljava/lang/String;Ljava/lang/String;I)V] in .../CompanionLink.cs: Listener; C# has onError(string, string)

Reads each `class X : AndroidJavaProxy` under Assets/RealityLog/Scripts and its
`base("<interface>")` (or a string constant in the same file), then `javap -s` on that interface
in the shipped AARs' classes.jar, else in the Android SDK's android.jar. Static, synthetic and
java.lang.Object methods are skipped; default methods are required (the proxy has no fallback).
Exit 1 naming every interface method without a C# match, or an interface found in no jar.

  python3 scripts/check_proxy_listeners.py [<oqc root>]
"""

from __future__ import annotations

import os
import re
import subprocess
import sys
import tempfile
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent.parent
PROXY = re.compile(r"class\s+(\w+)\s*:\s*AndroidJavaProxy\b")
BASE = re.compile(r":\s*base\(\s*(\"[^\"]+\"|[A-Za-z_][\w.]*)\s*\)")
CONST = r"const\s+string\s+{name}\s*=\s*\"([^\"]+)\""
METHOD = re.compile(r"\bpublic\s+(?:override\s+)?[\w.<>\[\]?]+\s+(\w+)\s*\(([^)]*)\)")
JAVA_METHOD = re.compile(r"^\s*(public|protected)?\s*([\w\s]*?)\b[\w.$\[\]<>?,]+\s+([\w$]+)\((.*)\);\s*$")

# JVM descriptor -> the C# type Unity's proxy passes for it.
PRIMITIVE = {"Z": "bool", "B": "sbyte", "C": "char", "S": "short", "I": "int", "J": "long", "F": "float", "D": "double"}
CSHARP_ALIAS = {
    "String": "string", "System.String": "string", "Boolean": "bool", "System.Boolean": "bool",
    "Int32": "int", "System.Int32": "int", "Int64": "long", "System.Int64": "long",
    "Single": "float", "System.Single": "float", "Double": "double", "System.Double": "double",
    "Int16": "short", "System.Int16": "short", "SByte": "sbyte", "System.SByte": "sbyte",
    "Char": "char", "System.Char": "char",
}
OBJECT_METHODS = {"equals", "hashCode", "toString"}


def descriptor_types(desc: str) -> list[str]:
    """`(Ljava/lang/String;I[B)V` -> ["string", "int", "sbyte[]"]; any other object is AndroidJavaObject."""
    args = desc[desc.index("(") + 1:desc.index(")")]
    out: list[str] = []
    i = 0
    while i < len(args):
        dims = 0
        while args[i] == "[":
            dims += 1
            i += 1
        if args[i] == "L":
            end = args.index(";", i)
            cls = args[i + 1:end]
            t = "string" if cls == "java/lang/String" else "AndroidJavaObject"
            i = end + 1
        else:
            t = PRIMITIVE[args[i]]
            i += 1
        out.append(t + "[]" * dims)
    return out


def csharp_type(param: str) -> str:
    words = [w for w in param.split("=")[0].split() if w not in ("ref", "in", "out", "params", "this")]
    t = " ".join(words[:-1]).replace(" ", "").rstrip("?")
    return CSHARP_ALIAS.get(t, t)


def split_params(params: str) -> list[str]:
    parts: list[str] = []
    depth, cur = 0, ""
    for ch in params:
        if ch in "<([":
            depth += 1
        elif ch in ">)]":
            depth -= 1
        if ch == "," and depth == 0:
            parts.append(cur)
            cur = ""
        else:
            cur += ch
    if cur.strip():
        parts.append(cur)
    return [csharp_type(p) for p in parts]


def class_body(text: str, start: int) -> str:
    open_at = text.index("{", start)
    depth = 0
    for i in range(open_at, len(text)):
        if text[i] == "{":
            depth += 1
        elif text[i] == "}":
            depth -= 1
            if depth == 0:
                return text[open_at:i + 1]
    raise ValueError("unbalanced class body")


def proxies(root: Path) -> list[tuple[str, str, set[tuple[str, tuple[str, ...]]]]]:
    """(C# class, Java interface, {(method, (param types...))}) for each AndroidJavaProxy."""
    found = []
    for source in sorted((root / "Assets" / "RealityLog" / "Scripts").rglob("*.cs")):
        text = source.read_text(encoding="utf-8")
        for m in PROXY.finditer(text):
            body = class_body(text, m.end())
            base = BASE.search(body)
            where = f"{source.relative_to(root)}: {m.group(1)}"
            if base is None:
                sys.exit(f"{where} is an AndroidJavaProxy with no base(\"<interface>\")")
            iface = base.group(1)
            if iface.startswith('"'):
                iface = iface.strip('"')
            else:
                const = re.search(CONST.format(name=re.escape(iface.split(".")[-1])), text)
                if const is None:
                    sys.exit(f"{where}: base({iface}) is not a string constant in that file")
                iface = const.group(1)
            methods = {(name, tuple(split_params(params))) for name, params in METHOD.findall(body)}
            found.append((where, iface, methods))
    return found


def android_jar(root: Path) -> Path | None:
    settings = (root / "ProjectSettings" / "ProjectSettings.asset").read_text(encoding="utf-8")
    target = re.search(r"AndroidTargetSdkVersion: (\d+)", settings)
    unity = re.search(r"m_EditorVersion: (\S+)", (root / "ProjectSettings" / "ProjectVersion.txt").read_text(encoding="utf-8"))
    sdks = [Path(os.environ.get("ANDROID_HOME", Path.home() / "Android" / "Sdk"))]
    if unity:
        sdks.insert(0, Path.home() / "p3/Unity/Hub/Editor" / unity.group(1) / "Editor/Data/PlaybackEngines/AndroidPlayer/SDK")
    jars = [j for sdk in sdks for j in sorted((sdk / "platforms").glob("android-*/android.jar"),
                                               key=lambda p: int(p.parent.name.split("-")[1]) if p.parent.name.split("-")[1].isdigit() else 0)]
    if target:
        exact = [j for j in jars if j.parent.name == f"android-{target.group(1)}"]
        if exact:
            return exact[0]
    return jars[-1] if jars else None


def interface_methods(jars: list[Path], iface: str) -> tuple[Path, list[tuple[str, str, str]]] | None:
    """(jar, [(name, descriptor, javap line)]) for the instance methods a proxy must answer."""
    for jar in jars:
        out = subprocess.run(["javap", "-s", "-cp", str(jar), iface], capture_output=True, text=True)
        if out.returncode != 0:
            continue
        lines = out.stdout.splitlines()
        methods = []
        for i, line in enumerate(lines):
            m = JAVA_METHOD.match(line)
            if not m or i + 1 >= len(lines) or "descriptor:" not in lines[i + 1]:
                continue
            modifiers, name = m.group(2).split(), m.group(3)
            if "static" in modifiers or "synthetic" in modifiers or name in OBJECT_METHODS or "$" in name:
                continue
            methods.append((name, lines[i + 1].split("descriptor:", 1)[1].strip(), line.strip()))
        return jar, methods
    return None


def main() -> int:
    root = Path(sys.argv[1]).resolve() if len(sys.argv) > 1 else HERE
    found = proxies(root)
    if not found:
        sys.exit("no AndroidJavaProxy classes found")
    plugins = root / "Assets" / "Plugins" / "Android"
    problems: list[str] = []
    checked = 0
    (HERE / "Builds").mkdir(exist_ok=True)  # gitignored; scratch stays in the checkout
    with tempfile.TemporaryDirectory(dir=HERE / "Builds") as tmp:
        jars: list[Path] = []
        for aar in sorted(plugins.glob("*.aar")):
            jar = Path(tmp) / f"{aar.stem}.classes.jar"
            with zipfile.ZipFile(aar) as z:
                jar.write_bytes(z.read("classes.jar"))
            jars.append(jar)
        platform = android_jar(root)
        if platform is not None:
            jars.append(platform)
        for where, iface, have in found:
            got = interface_methods(jars, iface)
            if got is None:
                problems.append(f"MISSING interface {iface} ({where}) in {', '.join(j.name for j in jars)}")
                continue
            jar, methods = got
            for name, desc, line in methods:
                checked += 1
                want = (name, tuple(descriptor_types(desc)))
                if want not in have:
                    args = ", ".join(want[1])
                    near = sorted(f"{n}({', '.join(p)})" for n, p in have if n == name) or ["none"]
                    problems.append(f"MISSING {iface}.{name}({args}) [{desc}] in {where}; C# has {', '.join(near)}")
            print(f"  {iface} ({jar.name}): {len(methods)} methods; {where}")
    if problems:
        print("\n".join(problems))
        print(f"FAIL: {len(problems)} Java interface methods have no C# AndroidJavaProxy method")
        return 1
    print(f"OK: {checked} interface methods in {len(found)} AndroidJavaProxy classes have a C# method")
    return 0


if __name__ == "__main__":
    sys.exit(main())
