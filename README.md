![Trailhead](images/banner.png)

Remote access for Jellyfin: a domain name, a certificate, the router and Jellyfin's settings, set up from the dashboard.

## Installing

Trailhead needs Jellyfin 12 or later. In Jellyfin, open **Dashboard → Plugins → Repositories** and add Campground,
the repository for AHouseOfBards' plugins:

```
https://ahouseofbards.github.io/Campground-Jellyfin/manifest.json
```

Then install Trailhead from the plugin list and restart Jellyfin.

## What you need

- Jellyfin 12 or later, and an administrator account with a password.
- A free [Dynu](https://www.dynu.com) account. Trailhead uses it for your domain name and its certificate.
- A router you can sign in to, in case it won't take the forward on its own.
- An internet connection that accepts connections from outside. Some mobile and satellite connections don't.

## Setting it up

Open **Dashboard → Plugins → Trailhead** and follow the steps. When it's done, use `https://` plus your domain name as the server in the Jellyfin apps.

Give this server a fixed address on your router (a DHCP reservation), so the forward keeps pointing at it.

If Jellyfin runs in Docker, publish Trailhead's port (8443 by default) as well as Jellyfin's. The page shows the exact line to add.

## What Trailhead changes

- **Your router:** one forward, from outside port 443 to Trailhead's port on this server. If the router won't use 443, Trailhead falls back to another port (10443, or Trailhead's own port). It only touches forwards it made.
- **Old forwards of Jellyfin's own ports:** if your router still forwards 8096 and 8920 (or the ports you moved Jellyfin to), or 1900 and 7359, to this server, the page offers to close them.
- **This server's firewall:** one rule for Trailhead's port. On Windows it covers Jellyfin's program on private networks, and on Public networks only if you press the button for it. Windows may ask for administrator permission on the server. On Linux the rule covers the port.
- **Jellyfin's network settings:** allow remote connections, accept Trailhead's forwarded visits, set your domain name as Jellyfin's outside address, and set your home networks.
- **Your Dynu account:** the domain name you picked, pointed at your home's internet (IP) address and kept up to date when it changes.

Jellyfin's own port stays as it was. Other Campground plugins can ask Trailhead to open ports for them; you approve each request on Trailhead's page.

## What becomes public

- **Your domain name.** Every certificate is listed in public logs, and scanners find new domain names within minutes.
- **Your home's internet (IP) address**, to anyone who looks up your domain name. It shows roughly which region you're in, not your street address.
- **The outside check.** Trailhead asks check-host.net to connect to your domain name during setup, when you press "Run checks now", and at most once a day after that. They keep a public record of each check. You can turn this off on Trailhead's page.

So give every account a strong password, the administrator most of all.

Trailhead also asks GitHub once a day for Jellyfin's newest release, so it can tell you when there's an update. You can turn that off too.

## Removing it

Press **Remove** on Trailhead's page. It takes away the router forward, the firewall rule and Trailhead's port, puts Jellyfin's settings back as they were (you can keep any of them), and deletes the domain name from Dynu if Trailhead made it. Jellyfin restarts afterwards.

If something goes wrong, **Download diagnostics** on the same page gives you a zip to share when you ask for help. Keys and tokens are always taken out, and so are your domain name and IP address unless you tick the box.

## Part of Campground

Trailhead is one of the [Campground](https://github.com/AHouseOfBards/Campground-Jellyfin) plugins for Jellyfin.

Trailhead is written with assistance from artificial intelligence models, but is still primarily built, tested and maintained by me, Bards.

## License

GPL-3.0. See [LICENSE](LICENSE).
