![Trailhead](images/banner.png)

Remote access for Jellyfin. One guided setup in the dashboard for a web address, a certificate, the router and Jellyfin's own settings.

**Status:** Beta (0.9.0). To try it, add this repository in **Dashboard → Plugins → Repositories**:
`https://raw.githubusercontent.com/AHouseOfBards/Trailhead/main/manifest.json`

## What you need

- Jellyfin 12 or later, and an administrator account with a password.
- A free [Dynu](https://www.dynu.com) account. Trailhead uses it for your web address and to prove to Let's Encrypt that the address is yours.
- A router you can sign in to, in case it won't take the forward on its own.
- An internet connection that accepts connections from outside. Some mobile and satellite connections don't, and Trailhead tells you if yours is one of them.

## Setting it up

Open **Dashboard → Plugins → Trailhead** and follow the steps:

1. **Your Dynu key.** Trailhead opens the Dynu page where you make an API key. Paste it in. Trailhead keeps it sealed on the server.
2. **Your name.** Pick an address such as `yourname.freeddns.org`. Trailhead claims it in your Dynu account.
3. **Set up remote access.** Trailhead checks your network, gets a certificate, sets Jellyfin up and asks your router to forward one port. Jellyfin restarts once along the way.
4. **The result.** You get your address, a QR code for your phone, and a check from outside. If the router wouldn't take the forward, the page shows the values to add, with steps for your router.

Then turn Wi-Fi off on your phone and open your address to try it for real.

## What Trailhead changes

- **Your router:** one forward, outside port 443 to Trailhead's port on this server. Trailhead only touches forwards it made, with one exception: if your router still forwards Jellyfin's own ports (8096 and 8920, or the ones you moved it to, and 1900 and 7359) to this server, the page offers to close them, and only does it when you press the button.
- **This server's firewall:** one rule for Trailhead's port, limited to Jellyfin's program and to private networks.
- **Jellyfin's network settings:** allow remote connections, trust Trailhead as a proxy, your published address, and your home networks. Each one is written down before it's changed, so it can be put back.
- **Your Dynu account:** the name you picked, pointed at your home's address and kept up to date when that address changes.

Trailhead also listens on its own port and passes the traffic to Jellyfin. Jellyfin's own port stays as it was.

## What becomes public

- **Your name.** Every certificate is listed in public logs, and scanners find new names within minutes. That's why Trailhead only opens the port once its checks pass.
- **Your home's address**, to anyone who looks up your name.
- **The outside check.** Trailhead asks check-host.net to connect to your address during setup, when you press "Run checks now", and at most once a day after that. They keep a public record of each check. You can turn this off on Trailhead's page.

Trailhead also asks GitHub once a day for Jellyfin's newest release, so it can tell you when there's an update. You can turn that off too.

## Staying safe

- Give every account a strong password, the administrator most of all.
- Keep Jellyfin up to date. Trailhead tells you when a new release is out.
- Don't forward Jellyfin's own ports (8096 and the others) on your router. Trailhead's one port is all you need.
- Give this server a fixed address on your router (a DHCP reservation), so the forward keeps pointing at it.
- Look at the "Needs attention" box on Trailhead's page now and then.

## Undoing it

Press **Remove** on Trailhead's page. It takes away the router forward, the firewall rule and Trailhead's listener, puts Jellyfin's settings back as they were (you can keep any of them), and deletes the name from Dynu if Trailhead made it. Jellyfin restarts afterwards.

If something goes wrong, **Download diagnostics** on the same page gives you a zip to share when you ask for help. Keys and tokens are always taken out, and so are your name and address unless you tick the box.

## For other plugins

Other Campground plugins can ask Trailhead to open ports for them. You approve each request on Trailhead's page, or let them through without asking. Trailhead closes them again when the plugin is turned off or removed.

## Part of Campground

Trailhead is one of the [Campground](https://github.com/AHouseOfBards/Campground-Jellyfin) plugins for Jellyfin.

Trailhead is written with assistance from artificial intelligence models, but is still primarily built, tested and maintained by me, Bards.

## License

GPL-3.0. See [LICENSE](LICENSE).
