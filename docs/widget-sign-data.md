# Widget sign data

`widgetQueryTypeSignData` carries a wallet and JSON `sign_data` object. Its wallet must include
`public_key` and `state_init`; the required JSON fields are `signature`, `address`, `timestamp`,
and `domain`. `payload` is optional and is validated when supplied. Clients sign for
`bot<bot_id>`. The signature timestamp must be no more than five minutes old and no more than one
minute in the future; the base64 signature must decode to 64 bytes. `Widgets:SignDomainTemplate` defaults to `bot{botId}`;
`{botId}` is replaced with the numeric bot ID and domain comparison ignores case.

The widget API assigns cryptographic signature verification to the bot: it must verify the
signature using the wallet `public_key` and check that the key matches the wallet address. This
TL flow has no bot-secret field; Testgram validates the query shape and forwards `sign_data` to
the bot.

Sources: [Telegram widget wallet queries](https://corefork.telegram.org/api/bots/widgets#wallet-queries),
[widgetQueryTypeSignData](https://corefork.telegram.org/constructor/widgetQueryTypeSignData),
[messages.getBotWidgetQueryAnswer](https://corefork.telegram.org/method/messages.getBotWidgetQueryAnswer),
[messages.setBotWidgetQueryAnswer](https://corefork.telegram.org/method/messages.setBotWidgetQueryAnswer).
