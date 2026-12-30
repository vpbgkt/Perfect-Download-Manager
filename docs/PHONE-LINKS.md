# Send links from your phone

Share a link on your phone and it arrives on your PC, where you choose whether to open it. No account, and the phone and PC can be on
different networks.

## Set it up once

1. In PDM, click the arrow next to **Add download**, choose **Send links from phone**, then **Pair a phone**.
2. Scan the code with your phone's camera and open the link. The code works once, for 5 minutes.
3. **Android:** tap **Add** on the page to put PDM in your Share menu.
   **iPhone:** iOS does not let web pages into the Share menu. The page explains how to make a
   shortcut that does the same, or you can paste links into the page.

## Use it

Tap **Share > PDM** in any app, choose how long the link may wait (1 hour to 7 days) and send.

PDM shows the link in a small window. Nothing opens until you press **Open**:

| The link is | What Open does |
|---|---|
| A web page | Opens it in your browser |
| A file | Asks where to save it. You can open it in the browser instead |

PDM keeps your last 10 links under **Send links from phone**, so you can open one later or again. They are grouped by
color: **New** is blue, **Not opened** is amber and **Opened** is green. You can remove each link or clear the list.

Links arrive while PDM is running. To get them right away, turn on **Start PDM with Windows and keep
it running** in the same window. There you can also remove a phone.

## Privacy

The phone encrypts every link, and only your PC can read it. Our relay deletes a link when it arrives or
expires. Details are in the [privacy policy](../PRIVACY.md#links-from-your-phone-optional).

## For developers

```
phone: website/send/  ──encrypted──▶  relay/ (Cloudflare Worker)  ──WebSocket──▶  src/PDM.PhoneLinks
```

- The code on the screen is a link to `/send/#p1.<box>.<pairing>.<secret>.<PC public key>`. The part after `#`
  is never sent to a server, so the relay does not learn the secret.
- Phone and PC agree on a key with ECDH P-256 and HKDF, and encrypt with AES-256-GCM. The two
  implementations, `website/send/protocol.js` and `src/PDM.PhoneLinks/PhoneLinkCrypto.cs`, are checked against the same test values.
- The relay has one Durable Object per PC. Its rules and limits are at the top of `relay/src/index.js`.
- Tests: `npm test` in `relay/`, and `tests/PDM.PhoneLinks.Tests`.
