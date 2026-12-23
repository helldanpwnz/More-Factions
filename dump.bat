@echo off
git add -A
git diff --cached -- . ":!dump.bat" ":!changes.txt" > changes.txt
git reset > nul