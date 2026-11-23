# Prompts

Every prompt Atlas sends to a chat model lives here as a versioned file, `<name>@v<n>.txt`, and is printed once in
the chapter that explains it (Appendix B catalogs them all). Except for Chapter 2's `baseline-answer@v1.txt`, each
file opens with the line `prompt: <name>@v<n>`, which becomes part of the cache key and of every run record.

Never edit a released version in place: copy it to the next version number and change the code that loads it.
