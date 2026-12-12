![Trailhead](images/banner.png)

Remote access for Jellyfin: a web address, a certificate, the router and Jellyfin's settings, set up from the dashboard.

## Installing

Trailhead is a 0.9.0 beta. In Jellyfin, open **Dashboard → Plugins → Repositories** (in Jellyfin 12.4 the button is "Manage Repositories") and add this repository:

```
https://raw.githubusercontent.com/AHouseOfBards/Trailhead/main/manifest.json
```

Then install Trailhead from the plugin list and restart Jellyfin.

## What you need

- Jellyfin 12 or later, and an administrator account with a password.
- A free [Dynu](https://www.dynu.com) account. Trailhead uses it for your web address and to prove to Let's Encrypt that the address is yours.
- A router you can sign in to, in case it won't take the forward on its own.
- An internet connection that accepts connections from outside. Some mobile and satellite connections don't, and Trailhead tells you if yours is one of them.

## Setting it up

Open **Dashboard → Plugins → Trailhead** and follow the steps. When it's done, use `https://` plus your web address as the server in the Jellyfin apps.

If Jellyfin runs in Docker, publish Trailhead's port (8443 by default) as well as Jellyfin's. The page shows the exact line to add.

## What Trailhead changes

- **Your router:** one forward, from outside port 443 to Trailhead's port on this server. If the router won't use 443, Trailhead falls back to another port (10443, or Trailhead's own port) and says so. It only touches forwards it made.
- **Old forwards of Jellyfin's own ports:** if your router still forwards 8096 and 8920 (or the ports you moved Jellyfin to), or 1900 and 7359, to this server, the page offers to close them. It does that only when you press the button.
- **This server's firewall:** one rule for Trailhead's port. On Windows it covers Jellyfin's program on private networks, and on Public networks only if you press the button for it; Windows may ask for administrator permission on the server when you do. On Linux the rule is limited to the port.
- **Jellyfin's network settings:** allow remote connections, accept Trailhead's forwarded visits, set your web address as Jellyfin's outside address, and set your home networks. Each one is written down before it's changed, so it can be put back.
- **Your Dynu account:** the web address you picked, pointed at your home's internet (IP) address and kept up to date when it changes.

Trailhead answers on its own port and passes visits to Jellyfin. Jellyfin's own port stays as it was.

## What becomes public

- **Your web address.** Every certificate is listed in public logs, and scanners find new addresses within minutes.
- **Your home's internet (IP) address**, to anyone who looks up your web address. It shows roughly which region you're in, not your street address.
- **The outside check.** Trailhead asks check-host.net to connect to your web address during setup, when you press "Run checks now", and at most once a day after that. They keep a public record of each check. You can turn this off on Trailhead's page.

Trailhead also asks GitHub once a day for Jellyfin's newest release, so it can tell you when there's an update. You can turn that off too.

So give every account a strong password, the administrator most of all.

Also give this server a fixed address on your router (a DHCP reservation), so the forward keeps pointing at it.

## Removing it

Press **Remove** on Trailhead's page. It takes away the router forward, the firewall rule and Trailhead's port, puts Jellyfin's settings back as they were (you can keep any of them), and deletes the web address from Dynu if Trailhead made it. Jellyfin restarts afterwards.

If something goes wrong, **Download diagnostics** on the same page gives you a zip to share when you ask for help. Keys and tokens are always taken out, and so are your web address and IP address unless you tick the box.

Other Campground plugins can ask Trailhead to open ports for them; you approve each request on Trailhead's page.

## Part of Campground

Trailhead is one of the [Campground](https://github.com/AHouseOfBards/Campground-Jellyfin) plugins for Jellyfin.

Trailhead is written with assistance from artificial intelligence models, but is still primarily built, tested and maintained by me, Bards.

## License

GPL-3.0. See [LICENSE](LICENSE).
