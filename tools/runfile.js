// Reads a finished run's file (/download?run=, see Archive in server/src/common.ts) for the run page: the deck and relics
// at the end, what happened on each floor, and every action of every fight.
//
//   const run = readRun(archive, game)     game: what the mod's --game-data wrote for the run's game version (tools/gamedata.py)
//
// The recordings are the game's own replays (CombatReplay): numbers packed bit by bit, in the order the game's Serialize
// methods write them. Each reader below follows the method of the class it is named after. After a game update compare them
// again (docs/game-update-checklist.md); tools/runfile_test.mjs reads real runs and shows if something moved.

/** Reads numbers of any width at any bit, lowest bit first (the game's PacketReader). */
export class Bits {
  constructor(bytes, at = 0) { this.bytes = bytes; this.at = at; this.end = bytes.length * 8; }
  uint(width = 32) {
    if (this.at + width > this.end) throw new RangeError("the recording ends too early");
    let value = 0, scale = 1, left = width;
    while (left > 0) {
      const bit = this.at & 7, take = Math.min(8 - bit, left);
      value += ((this.bytes[this.at >> 3] >> bit) & ((1 << take) - 1)) * scale;
      scale *= 1 << take; this.at += take; left -= take;
    }
    return value;
  }
  int() { return this.uint() | 0; }
  bool() { return this.uint(1) === 1; }
  skip(width) { this.at += width; if (this.at > this.end) throw new RangeError("the recording ends too early"); }
  count(most = 100000) {
    const n = this.uint();
    if (n > most) throw new RangeError("a list too long to be one");
    return n;
  }
  list(read) { return Array.from({ length: this.count() }, () => read()); }
  float() { return new DataView(Uint32Array.of(this.uint()).buffer).getFloat32(0, true); }
  text() {
    const out = new Uint8Array(this.count(10000));
    for (let i = 0; i < out.length; i++) out[i] = this.uint(8);
    return new TextDecoder().decode(out);
  }
}

// Monsters that fight for the player (PlayerCmd.AddPet). A recording doesn't say whose side anyone is on.
const PETS = new Set(["OSTY", "BYRDPIP", "BYRDINE_MONSTER", "PAELS_LEGION", "WUPPY"]);

class Replay extends Bits {
  constructor(bytes, game) {
    super(bytes);
    this.game = game; this.w = game.bits;
    this.old = game.version === "v0.111.1"; // which wrote a few fields less
  }

  id() { return this.game.entries[this.uint(this.w.entry)]; }
  fullId() { this.skip(this.w.category); return this.id(); }
  ids() { return this.list(() => this.id()); }
  maybe(read) { return this.bool() ? read() : null; }

  // ---- What cards and relics keep ----
  properties() {
    const some = (read) => { if (this.bool()) for (let n = this.uint(8); n > 0; n--) { this.skip(this.w.property); read(); } };
    some(() => this.skip(32));
    some(() => this.list(() => this.skip(32)));
    some(() => this.skip(1));
    some(() => this.fullId());
    some(() => this.card());
    some(() => this.list(() => this.card()));
    some(() => this.text());
  }
  card() {
    const card = { id: this.id(), up: this.uint(8), enchant: null, floor: null };
    if (this.bool()) { card.enchant = { id: this.id(), amount: this.uint(8) }; this.maybe(() => this.properties()); }
    this.maybe(() => this.properties());
    card.floor = this.maybe(() => this.uint(8));
    return card;
  }
  relic() {
    const id = this.id();
    this.maybe(() => this.properties());
    return { id, floor: this.maybe(() => this.uint(8)) };
  }

  // ---- The run as it was saved (SerializableRun) ----
  run() {
    this.skip(32);
    this.list(() => this.act());
    this.list(() => { this.id(); this.maybe(() => this.properties()); });
    this.maybe(() => this.skip(64));
    this.skip(this.w.GameMode);
    this.skip(4);
    this.ids();
    this.maybe(() => this.room());
    this.skip(4 * 32);
    const players = this.list(() => this.player());
    this.rng("RunRngType", () => this.text());
    this.grabBag();
    this.list(() => this.skip(16));
    const acts = this.list(() => this.list(() => this.floor()));
    this.skip(3 * 64);
    const run = { player: players[0], acts, seconds: 0, ascension: 0 };
    this.at -= 64; run.seconds = this.uint(32); this.skip(32); // RunTime
    this.skip(64);
    run.ascension = this.uint(8);
    this.maybe(() => this.list(() => { this.skip(64); this.list(() => { this.skip(1); this.skip(this.uint(16) * (13 + 16)); }); }));
    this.skip(1 + 32 + 1 + (this.old ? 0 : 1));
    this.skip(32 + (this.old ? 0 : 1));
    return run;
  }
  act() {
    this.id();
    this.ids(); this.skip(32);
    this.ids(); this.skip(32);
    this.ids(); this.skip(32);
    this.skip(32);
    for (let i = 0; i < 3; i++) this.maybe(() => this.id());
    this.maybe(() => {
      const point = () => { this.skip(16 + 8 + 1); this.skip(this.uint(8) * 16); };
      this.skip(16); point(); point();
      this.maybe(point);
      for (let n = this.uint(16); n > 0; n--) point();
      this.skip(this.uint(8) * 16);
    });
  }
  room() {
    this.skip(32);
    this.maybe(() => this.id());
    this.maybe(() => this.id());
    this.skip(32 + 1);
    this.list(() => { this.skip(64); this.list(() => this.reward()); });
    this.maybe(() => this.id());
    this.skip(1);
    this.list(() => { this.text(); this.text(); });
  }
  reward() {
    const SPECIAL_CARD = 7;
    const kind = this.uint();
    this.fullId();
    if (kind === SPECIAL_CARD) this.card();
    this.skip(32 + 1 + this.w.CardCreationSource + this.w.CardRarityOddsType);
    this.ids();
    this.skip(32);
    this.id();
  }
  rng(kind, seed) {
    seed();
    for (let n = this.uint(8); n > 0; n--) this.skip(this.w[kind] + 32 + 4 * 64);
  }
  grabBag() { this.list(() => { this.skip(this.w.RelicRarity); this.ids(); }); }
  player() {
    this.skip(64);
    const p = { character: this.id(), hp: this.int(), max: this.int() };
    this.skip(16 + 8);
    p.gold = this.int();
    this.skip(16);
    p.deck = this.list(() => this.card());
    p.relics = this.list(() => this.relic());
    p.potions = this.list(() => { const id = this.id(); this.skip(4); return id; });
    this.rng("PlayerRngType", () => this.skip(64));
    this.skip(2 * 32);
    this.grabBag();
    this.skip(32 + 32 + 1 + 32 + 32 + (this.old ? 0 : 1));
    this.list(() => this.skip(this.w.epoch));
    this.ids();
    this.skip(16 + (this.old ? 0 : 32));
    const seen = () => this.list(() => this.fullId());
    seen(); seen();
    this.list(() => this.skip(this.w.epoch));
    seen(); seen();
    return p;
  }

  // ---- The history of one floor (MapPointHistoryEntry) ----
  floor() {
    const point = this.game.mapPoints[this.uint(this.w.MapPointType)];
    const rooms = this.list(() => ({ kind: this.game.rooms[this.uint(this.w.RoomType)], id: this.maybe(() => this.fullId()),
      monsters: this.ids(), turns: this.int() }));
    return { point, rooms, ...this.list(() => this.stats())[0] };
  }
  stats() {
    const s = {}, n = () => this.int();
    this.skip(64);
    s.goldGained = n(); s.goldSpent = n(); s.goldLost = n(); s.goldStolen = n(); n();
    s.gold = n(); s.hp = n(); s.max = n(); s.damage = n(); s.healed = n(); s.maxGained = n(); s.maxLost = n();
    s.options = this.list(() => this.option());
    s.ancient = this.list(() => ({ table: this.text(), key: this.text(), picked: this.bool() }));
    s.gained = this.list(() => this.card());
    s.cards = this.list(() => ({ ...this.card(), picked: this.bool() }));
    s.relics = this.list(() => ({ id: this.id(), picked: this.bool() }));
    s.potions = this.list(() => ({ id: this.id(), picked: this.bool() }));
    if (!this.old && this.count()) throw new Error("Blitz runs aren't ranked, and can't be read here"); // BlitzMerchantChoices
    s.potionsDiscarded = this.ids(); s.potionsUsed = this.ids();
    s.removed = this.list(() => this.card());
    s.relicsRemoved = this.ids();
    s.enchanted = this.list(() => ({ ...this.card(), with: this.id() }));
    s.transformed = this.list(() => ({ from: this.card(), to: this.card() }));
    s.upgraded = this.ids(); s.downgraded = this.ids();
    this.list(() => this.option()); // the game writes the options twice
    s.rest = this.list(() => this.text());
    s.boughtRelics = this.ids(); s.boughtPotions = this.ids(); s.boughtColorless = this.ids(); s.quests = this.ids();
    this.skip(1);
    return s;
  }
  option() {
    const o = { table: this.text(), key: this.text(), values: {} };
    this.maybe(() => this.list(() => {
      const name = this.text(), kind = this.uint(this.w.DynamicVarType);
      if (kind === 2 || kind === 4) o.values[name] = this.text();
      else if (kind === 1 || kind === 3) o.values[name] = this.float();
      else if (kind === 5) o.values[name] = this.bool();
      else throw new RangeError("an event value of an unknown kind");
    }));
    return o;
  }

  // ---- The fight after each action (ReplayChecksumData, NetFullCombatState) ----
  state() {
    this.skip(64);
    const s = { after: this.text() };
    const creatures = this.list(() => ({ id: this.maybe(() => this.id()), player: this.maybe(() => { this.skip(64); return true; }) ?? false,
      hp: this.int(), max: this.int(), block: this.int(), powers: this.list(() => ({ id: this.id(), amount: this.int() })) }));
    s.me = creatures.find(c => c.player) ?? null;
    s.enemies = creatures.filter(c => !c.player && !PETS.has(c.id));
    Object.assign(s, this.list(() => this.fighter())[0]);
    this.rng("RunRngType", () => this.text());
    this.list(() => this.skip(32)); this.list(() => this.skip(32));
    this.maybe(() => this.skip(32)); this.maybe(() => this.skip(32));
    return s;
  }
  fighter() {
    this.skip(64); this.id();
    const p = { turn: this.int() };
    this.skip(this.w.PlayerTurnPhase);
    p.energy = this.int();
    this.skip(3 * 32);
    p.piles = {};
    this.list(() => {
      const pile = this.game.piles[this.uint()];
      p.piles[pile] = this.list(() => {
        const card = this.card();
        this.maybe(() => { this.id(); this.skip(32); });
        this.maybe(() => this.skip(32));
        this.maybe(() => this.skip(this.uint(3) * this.w.CardKeyword));
        return card;
      });
    });
    p.potions = this.ids();
    this.list(() => this.relic());
    this.list(() => { this.id(); this.skip(32); });
    if (!this.old) this.list(() => this.skip(32));
    this.rng("PlayerRngType", () => this.skip(64));
    this.grabBag();
    return p;
  }

  /**
   * The states of a room, in order. Between them and the run are the player's inputs, of dozens of kinds. Rather than read
   * those, this looks for the first state: its number is in the header, and the right place is the only one from where the
   * states run exactly to the end of the file.
   */
  states(first) {
    const from = this.at;
    if (this.end - from < 8 + 64) return []; // two empty lists
    for (let at = from + 32; at + 128 < this.end; at++) {
      this.at = at + 32;
      if (this.uint() !== first) continue;
      this.at = at;
      try {
        const states = this.list(() => this.state());
        if (states.length && this.end - this.at < 8) return states;
      } catch (e) { if (!(e instanceof RangeError)) throw e; }
    }
    // Rooms without a fight end in an empty list, before the up to 7 bits that fill the last byte.
    const zeros = (at) => { this.at = at; return this.uint() === 0; };
    return Array.from({ length: 8 }, (_, i) => zeros(this.end - 32 - i)).some(Boolean) ? [] : null;
  }

  open() {
    const version = this.text();
    this.text();
    const ids = this.uint();
    if (ids !== this.game.ids) throw new Error(`recorded by ${version}, which numbers things differently from ${this.game.version}`);
    this.list(() => this.skip(32)); this.list(() => this.skip(32));
    this.skip(32);
    const first = this.uint();
    this.skip(32);
    return { first, run: this.run() };
  }
}

const bytesOf = (base64) => Uint8Array.from(atob(base64), c => c.charCodeAt(0));

/** HP the enemies lost from one state to the next, one that died included. New ones count from their full HP. */
function lost(before, after) {
  let total = 0, next = 0;
  for (const e of before) {
    const i = after.findIndex((x, i) => i >= next && x.id === e.id && x.max === e.max);
    if (i < 0) { total += e.hp; continue; }
    total += Math.max(0, e.hp - after[i].hp);
    next = i + 1;
  }
  return total;
}

/** The upgrade a card had when it was played: it left the hand, so compare the hand before and after. */
function playedUpgrade(id, before, after) {
  const levels = (s) => (s?.piles.Hand ?? []).filter(c => c.id === id).map(c => c.up);
  const now = levels(after);
  for (const up of levels(before)) { const i = now.indexOf(up); if (i < 0) return up; now.splice(i, 1); }
  const elsewhere = Object.values(after.piles).flat().find(c => c.id === id);
  return elsewhere?.up ?? 0;
}

/** A room's states as turns: what was played, what it did, and how the enemies stood at the turn's end. */
export function turnsOf(states) {
  const turns = [];
  let before = null;
  for (const s of states) {
    if (!s.me || !s.turn) continue;
    if (turns.at(-1)?.turn !== s.turn) turns.push({ turn: s.turn, plays: [], dealt: 0, lost: 0 });
    const t = turns.at(-1), card = /PlayCardAction card: CARD\.(\w+)/.exec(s.after)?.[1];
    if (card) t.plays.push({ kind: "card", id: card, up: playedUpgrade(card, before, s) });
    else if (/UsePotion/.test(s.after) && before) {
      const left = [...s.potions];
      const used = before.potions.find(p => { const i = left.indexOf(p); if (i < 0) return true; left.splice(i, 1); return false; });
      t.plays.push({ kind: "potion", id: used ?? null });
    }
    if (before) { t.dealt += lost(before.enemies, s.enemies); t.lost += Math.max(0, before.me.hp - s.me.hp); }
    t.hp = s.me.hp;
    t.enemies = s.enemies.map(e => ({ id: e.id, hp: e.hp, max: e.max }));
    before = s;
  }
  return turns;
}

export function readRun(archive, game) {
  const names = Object.keys(archive.segments).sort(), file = (n) => new Replay(bytesOf(archive.segments[n][n]), game);
  if (!names.length) throw new Error("this run has no recordings");
  const last = file(names.at(-1)).open().run, fights = new Map();
  let unread = 0;
  for (const name of names) {
    if (name.endsWith("_end.mcr")) continue;
    const r = file(name), { first, run } = r.open(), states = r.states(first);
    if (!states) { unread++; continue; }
    // A room is recorded from the save made on entering it, so its own floor isn't in that save's history yet. After
    // quitting in a fight and continuing, the new recording holds the whole room again: the newest is the one that counts.
    const floor = run.acts.flat().length + 1, fight = states.filter(s => s.me && s.turn);
    if (fight.length) fights.set(floor, fight);
  }
  const floors = last.acts.flatMap((act, a) => act.map(f => ({ act: a + 1, ...f }))).map((f, i) => ({ n: i + 1, ...f }));
  // As the mod's replay viewer finds them (ReplayViewer.FloorOf): a file is named after the floor the player came from.
  const recorded = new Set(names.map(n => Number(/^\d{3}_act\d+_floor(\d+)\.mcr$/.exec(n)?.[1] ?? NaN) + 1));
  for (const f of floors) {
    f.recorded = recorded.has(f.n);
    if (fights.has(f.n)) f.fight = turnsOf(fights.get(f.n));
  }
  return { ...last.player, ascension: last.ascension, seconds: last.seconds, floors, ended: names.at(-1).endsWith("_end.mcr"), unread };
}
