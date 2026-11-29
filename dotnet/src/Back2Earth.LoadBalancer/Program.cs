using Back2Earth.LoadBalancer;

// Back2Earth load balancer: sits where the companion server used to (127.0.0.1:8787,
// behind Caddy) and spreads players over several companion-server processes.
// Config: appsettings.json, or env vars like LoadBalancer__Backends__0__Url.
LoadBalancerApp.Create(args).Run();
