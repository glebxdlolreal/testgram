// Run with mongosh tg --quiet --file scripts/retire-qa237lake.js.
// Preview by default. Set LAKE_MODE=backup for canonical EJSON, then
// LAKE_MODE=apply and LAKE_SHA256=<digest of backup including final LF>.
// No transaction support on standalone MongoDB. Freeze this series before deletion.
const mode = process.env.LAKE_MODE || "preview";
const id = 812371;
const title = "QA237Lake";
const slug = /^QA237Lake-[0-9]+$/;
const filters = {
    "star-gifts": { GiftId: id },
    "unique-star-gifts": { GiftId: id },
    "saved-star-gifts": { GiftId: id },
    "star-gift-offers": { Slug: slug },
    "star-gift-upgrade-config": { GiftId: id },
    counters: { _id: "unique-gift-num-812371" }
};
const guards = {
    "star-gifts": { $nor: [{ GiftId: id }, { Title: title }] },
    "unique-star-gifts": { $nor: [{ GiftId: id }, { Slug: slug }] },
    "saved-star-gifts": { $nor: [{ GiftId: id }, { UniqueSlug: slug }] }
};
function snapshot() {
    return Object.fromEntries(Object.entries(filters).map(([name, filter]) =>
        [name, db[name].find(filter).sort({_id: 1}).toArray()]));
}
function serialize(data) {
    return EJSON.stringify(data, {relaxed: false});
}
function check(condition, message) {
    if (!condition) throw new Error(message);
}
const rows = snapshot();
const catalog = rows["star-gifts"];
const unique = rows["unique-star-gifts"];
const saved = rows["saved-star-gifts"];
const total = Object.values(rows).flat().length;
check(!total || (catalog.length === 1 && catalog[0].Title === title && catalog[0].Hidden === true),
    "Expected the hidden QA237Lake fixture");
check(unique.every(g => g.Title === title && slug.test(g.Slug)) &&
    saved.every(g => slug.test(g.UniqueSlug)), "Unexpected gift identity");
check(rows["star-gift-offers"].every(o => o.Resolved === true), "Unsettled offer");
const refs = [{"Items.Slug": slug}, {"Items.SavedId": {$in: unique.map(g => g.UniqueId)}}];
for (const g of saved) {
    refs.push({OwnerUserId: g.OwnerUserId, OwnerChannelId: g.OwnerChannelId,
        "Items.MsgId": {$in: [g.MessageId, g.LocalMsgId].filter(x => x > 0)}});
}
check(!db["star-gift-collections"].findOne({$or: refs}), "Collection references require review");

if (mode === "backup") {
    print(serialize(rows));
} else {
    for (const [name, docs] of Object.entries(rows)) print(name, docs.length);
}
if (mode === "apply" && total) {
    const digest = require("crypto").createHash("sha256").update(serialize(rows) + "\n").digest("hex");
    check(digest === process.env.LAKE_SHA256, "Backup missing or stale");
    for (const [name, validator] of Object.entries(guards)) {
        const options = db.getCollectionInfos({name})[0].options;
        check(!options.validator || serialize(options.validator) === serialize(validator),
            "Refusing to replace another validator on " + name);
    }
    for (const [name, validator] of Object.entries(guards)) {
        check(db.runCommand({collMod: name, validator, validationLevel: "strict",
            validationAction: "error"}).ok, "Cannot guard " + name);
    }
    check(serialize(snapshot()) === serialize(rows), "Data changed, refresh backup");
    // Keep the catalogue entry until last so interrupted runs can resume.
    for (const [name, docs] of Object.entries(rows).reverse()) {
        const result = db[name].deleteMany({...filters[name], _id: {$in: docs.map(d => d._id)}});
        check(result.deletedCount === docs.length, "Concurrent change in " + name);
    }
    check(!Object.values(snapshot()).flat().length, "Unexpected remaining rows");
    print("Retired QA237Lake");
}
