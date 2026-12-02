# WhatsApp

Collision Engineers' WhatsApp chats and messages, read from WhatsApp Desktop
on the office PC by a small background reader that sends them to Pegasus.
Pegasus keeps them for staff to link to contacts and Cases. It never sends
anything to WhatsApp or changes anything in it, and WhatsApp never creates a
Case.

## In short

- The reader runs on the office PC beside WhatsApp Desktop. It reads that
  application's local data without changing it and sends messages, receipts
  and images to Pegasus over HTTPS. WhatsApp Desktop's session and settings
  are left as they are.
- Text from every chat is kept. Images and documents are kept only from
  chats staff have confirmed a link to a contact for.
- A phone number may suggest that a chat belongs to a contact; staff confirm
  or dismiss the suggestion.
- WhatsApp shows nowhere in Pegasus, and its endpoints answer 404, unless
  `WhatsApp:BridgeToken` is configured ([configuration](../engineering/configuration.md)).

## What Pegasus keeps

- **The directory**, kept permanently: each chat (a group or a one-to-one
  conversation) with its name, its last activity and its unread counts; each
  group's members with their phone numbers and whether they administer the
  group; and the identities WhatsApp uses for a person with the phone number
  and names they stand for.
- **Messages**, with their text or caption, sender, time, type, delivery
  state, quoted reply, reactions, edits and revocations, the registrations
  the reader found in them, and per-recipient receipts for group messages.
  Each message has one provider id, so a batch sent twice stores once.
- **Images and documents** from chats with a confirmed contact link, held
  in the intake staging container by their SHA-256 until they are filed on
  a Case or expire.
- **Chat–contact links**, one per chat and contact, each *Suggested*,
  *Confirmed* or *Dismissed*, with its evidence, who decided it and when.
- **Case links**, one per message and Case while the link stands, with who
  made it, why and when, and who unlinked it.
- **The reader's own report**: the machine, whether WhatsApp is open, how
  many keys it loaded and how many records it could not decrypt or decode,
  its last report and its last accepted batch.

## Retention

- A message not linked to a Case, and the files staged for it, are kept for
  the number of days set under Administration › Configuration, 1 to 14, 14
  unless changed, and then deleted.
- A message linked to a Case, a message an Image Intake item was made from,
  the files filed from them, and everything in the directory are kept
  permanently.
- Whether photos from chats linked to a contact are received into Image
  Intake is a stored setting, on by default. It is not edited on a page.

## Where it appears

- **Administration › Configuration** has a WhatsApp panel with the number of
  days messages not linked to a Case are kept, on its own Save like the other panels. The
  panel shows only where `WhatsApp:BridgeToken` is configured.
- **Administration › Health** has a WhatsApp row ([administration](administration.md#service-health)).
  The row is a report of the reader's last report and raises no alert.
