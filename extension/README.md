# SkjoldDNS for Firefox

A toolbar button for SkjoldDNS: pause blocking for 1 minute, 5 minutes, 30 minutes, an hour or until you turn it
back on (for every instance of the group, like the switch in the web UI), and see how much was stopped in the last
24 hours, across all instances.

## Setting it up

1. In SkjoldDNS, create a **full access** API key under Settings → Password & API keys (a read-only key can show
   the numbers but can't pause blocking).
2. Open the extension's settings (the ⚙ in its popup, or about:addons → SkjoldDNS → Preferences), enter the
   address of one or more instances, such as `https://10.10.43.11:9443`, one per line, and the key. The first
   address that answers is used, so a second instance is a fallback.
3. SkjoldDNS uses its own certificate, so Firefox must have accepted it: open the address in a tab once and accept
   the warning, in the same Firefox profile.

The key is kept in this Firefox profile only (extension storage) and sent only to the addresses you entered.

## Trying a change

`npm install` once, then:

- `npm run lint` checks it the way addons.mozilla.org does.
- In Firefox, `about:debugging` → This Firefox → *Load Temporary Add-on…* → pick `manifest.json` in this folder.
  It stays until Firefox restarts, and it uses your normal profile, so the certificate you accepted counts.
  (`npm start` opens a separate Firefox with it instead; that profile hasn't accepted the certificate.)

## Installing it for good

Firefox only keeps extensions that Mozilla has signed. *Unlisted* signing does that without publishing it:

1. Get API credentials at <https://addons.mozilla.org/developers/addon/api/key/> (signed in with your Mozilla
   account).
2. Raise `version` in `manifest.json` (every signed upload needs a new one).
3. Sign it:

   ```sh
   WEB_EXT_API_KEY=user:… WEB_EXT_API_SECRET=… npm run sign
   ```

   The automatic review usually takes a few minutes; the signed `.xpi` lands in `web-ext-artifacts/`.
4. In Firefox: about:addons → ⚙ → *Install Add-on From File…* → the `.xpi`.
