using Back2Earth.Backend;

// Back2Earth backend in C#: a drop-in replacement for server/companion_server.py.
// Same environment variables (COMPANION_PORT, GEMINI_API_KEY, ELEVENLABS_API_KEY,
// DATABASE_URL, ...), same routes and responses.
BackendApp.Create(args).Run();
