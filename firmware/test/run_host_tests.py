#!/usr/bin/env python3
"""Compiles and runs host_test.cpp with the computer's own C++ compiler (g++, clang++ or Visual Studio's cl)."""
import pathlib
import shutil
import subprocess
import sys
import tempfile

TEST = pathlib.Path(__file__).resolve().parent
MAIN = TEST.parent / "main"
CAPTURES = TEST.parent.parent / "captures"
SRC = [str(TEST / "host_test.cpp")] + [str(MAIN / f"{n}.cpp") for n in ("util", "args", "config", "image", "link_parser", "commands")]

cxx = next((c for c in ("g++", "clang++", "cl") if shutil.which(c)), None)
if not cxx:
    sys.exit("No C++ compiler found. On Windows start this in the 'Developer Command Prompt for VS'.")
with tempfile.TemporaryDirectory() as tmp:
    exe = str(pathlib.Path(tmp) / "host_test.exe")
    if cxx == "cl":
        cmd = [cxx, "/nologo", "/std:c++20", "/EHsc", "/utf-8", "/W3", "/wd4018", "/wd4267", "/FImsvc.h", "/D_CRT_SECURE_NO_WARNINGS",
               "/I", str(TEST / "host"), "/Fo" + tmp + "\\", "/Fe" + exe] + SRC
    else:
        cmd = [cxx, "-std=gnu++20", "-Wall", "-Wextra", "-Werror", "-fsanitize=address,undefined", "-g", "-I", str(TEST / "host"), "-o", exe] + SRC
    subprocess.run(cmd, check=True, cwd=tmp)
    sys.exit(subprocess.run([exe, str(CAPTURES / "dump_raw_stream.txt"), str(CAPTURES / "dump_2026-12-06.bin")]).returncode)
