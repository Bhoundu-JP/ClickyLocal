"""Builds dist/ClickyLocal.exe with Whisper, Piper and the built-in AI appended as one payload.
Run from the project folder:  python tools/build_bundle.py
Needs bundle/llama (llama.cpp server + model.gguf + mmproj.gguf) and the Whisper/Piper folders in %APPDATA%/ClickyLocal."""
import os, shutil, struct, subprocess, sys, zipfile

root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
data = os.path.join(os.environ["APPDATA"], "ClickyLocal")
dist = os.path.join(root, "dist")
exe = os.path.join(dist, "ClickyLocal.exe")
payload = os.path.join(root, "bundle", "payload.zip")

subprocess.run(["taskkill", "/IM", "ClickyLocal.exe", "/F"], capture_output=True)
subprocess.run(["dotnet", "publish", os.path.join(root, "ClickyLocal.csproj"), "-c", "Release", "-r", "win-x64",
                "--self-contained", "true", "-p:PublishSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true",
                "-p:EnableCompressionInSingleFile=false", "-o", dist], check=True, cwd=root)

keep_exe = {"llama-server.exe"}
sources = []  # (disk path, name inside the payload)
for sub in ("whisper", "piper"):
    base = os.path.join(data, sub)
    for d, _, files in os.walk(base):
        for f in files:
            p = os.path.join(d, f)
            sources.append((p, sub + "/" + os.path.relpath(p, base).replace("\\", "/")))
ext = os.path.join(root, "extension")
for d, _, files in os.walk(ext):
    for f in files:
        p = os.path.join(d, f)
        sources.append((p, "extension-src/" + os.path.relpath(p, ext).replace("\\", "/")))
llama = os.path.join(root, "bundle", "llama")
for f in os.listdir(llama):
    p = os.path.join(llama, f)
    if not os.path.isfile(p): continue
    if f.endswith(".exe") and f not in keep_exe: continue
    if f in ("model.gguf", "mmproj.gguf") or f.endswith(".dll") or f in keep_exe or f.startswith("LICENSE"):
        sources.append((p, "llama/" + f))
for f in ("msvcp140.dll", "vcruntime140.dll", "vcruntime140_1.dll", "vcomp140.dll"):
    sources.append((os.path.join(data, "whisper", f), "llama/" + f))

with zipfile.ZipFile(payload, "w", zipfile.ZIP_STORED, allowZip64=True) as z:
    for p, name in sources:
        z.write(p, name)
size = os.path.getsize(payload)
with open(exe, "ab") as out, open(payload, "rb") as src:
    shutil.copyfileobj(src, out, 1 << 24)
    out.write(struct.pack("<q", size) + b"CLKYPAY1")
os.remove(payload)
print("built", exe, round(os.path.getsize(exe) / 2**30, 2), "GB,", len(sources), "files")
