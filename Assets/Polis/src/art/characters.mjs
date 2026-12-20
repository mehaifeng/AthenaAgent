// 人物表：雅典娜、你（玩家）、十位职业居民（与 C# 的 PolisResidentKind 一一对应，名字是 camelCase；黄金侍女 2026-10-13 拿掉了）。
// 视距较远时靠剪影与明暗辨认人物（帽子、长短衣、手里的家什）。调色时略提亮雅典娜的轮廓。
// 玩家是穿深蓝希顿的长发女子。半身像（busts.mjs）用同一套设定。
import { buildFigure } from './rig.mjs';

/** 居民的名字（camelCase），与 C# 一致。 */
export const RESIDENTS = Object.freeze([
  'surveyor', 'scribe', 'accountant', 'smith', 'sailor', 'librarian', 'herald', 'painter', 'artisan', 'priestess',
]);

/**
 * 每位居民做事的样子（poses.mjs 的 work 变体）与他待的地方（公共地块的名字 + 相对那块地的落脚点）。
 * station：有工位的居民站在工位上、面朝活儿（world.mjs 的 stationFor）——手上的活儿（锤落在砧面上、凿刃抵着石面、笔尖落在画面上）
 * 是按工位的站法解出来的，所以他们不出门闲逛。
 */
export const RESIDENT_ROLES = Object.freeze({
  surveyor: { work: 'survey', site: 'agora', spot: [3.2, 3.6], facing: -0.6 },
  scribe: { work: 'write', site: 'library', spot: [-2.8, 6.2], facing: 0.3 },
  accountant: { work: 'count', site: 'market', spot: [4.2, 5.4], facing: -0.4 },
  smith: { work: 'forge', site: 'forge', spot: [1.6, 1.6], facing: -1.2, station: { in: 'forge', key: 'forge' } },
  sailor: { work: 'haul', site: 'harbor', spot: [0.98, 19], facing: Math.PI / 2, station: { in: 'harbor', key: 'haul' } },
  librarian: { work: 'shelve', site: 'library', spot: [2.2, 6.1], facing: 0.2 },
  herald: { work: 'announce', site: 'agora', spot: [-4.4, -2.05], facing: 0.6, fixed: true },
  painter: { work: 'paint', site: 'agora', spot: [-4.8, 4.1], facing: 0.65, station: { in: 'agora', key: 'paint' } },
  artisan: { work: 'carve', site: 'forge', spot: [-2.4, 2.4], facing: 0.8, station: { in: 'forge', key: 'carve' } },
  priestess: { work: 'tend', site: 'temple', spot: [2.0, 6.6], facing: -0.3 },
});

/**
 * 人物参数（rig.buildFigure 吃的那一份）。cloth 是材质的名字或衣料深浅的档位，建骨架时换成材质。
 * carry：走和停的时候拿在手里的家什（poses.mjs 的 CARRY_GRIPS）——远看认得出是谁，不只在做事的那几秒。
 * face（M3 近景）：age / jaw / nose / female，和半身像（busts.mjs 的 CHARACTERS）是同一个人的同一张脸。
 */
export const CHARACTER_SPECS = Object.freeze({
  // 雅典娜做事的样子按工具类别（workVariantFor）：读、写、锻、召唤、收缆（取网页）——每样手里都有对应的东西，收缆也有一根缆。
  // M3：她走路（3.2 米 / 秒、步幅 1.6），不再滑行。bearing：抬着下巴、挺着胸（rig.mjs）
  athena: { height: 1.9, bearing: { head: -0.03, spine: -0.035 }, garment: 'peplos', cloth: 'cloth', hair: 'athena', headgear: 'fillet', highlight: true, sandals: 'tyrrhenian', stride: 1.6, face: { female: true, age: 'young', jaw: 0.3, nose: 0.95 }, props: ['scrollOpen', 'tablet', 'stylus', 'hammer', 'gift', 'sealed', 'scroll', 'rope'] },
  // 你：一位年轻女子，中分的长发披到背上（弹簧骨），女式的希顿（2026-10-12：不再戴兜帽、穿斜披的外衣）
  player: { height: 1.68, garment: 'chiton', cloth: 'playerCloth', hair: 'player', build: 0.94, face: { female: true, age: 'young', jaw: 0.28, nose: 0.92 }, props: [] },
  surveyor: { height: 1.76, garment: 'himation', cloth: 2, hair: 'surveyor', beard: 'short', headgear: 'petasos', face: { age: 'adult', jaw: 0.55, nose: 1.08 }, props: ['rod'], carry: { side: 'R', grip: 'staff', prop: 'rod' } },
  scribe: { height: 1.7, garment: 'chiton', cloth: 1, hair: 'scribe', headgear: 'headband', face: { age: 'young', jaw: 0.4, nose: 0.95 }, props: ['tablet', 'stylus', 'gift'], carry: { side: 'L', grip: 'hug', prop: 'tablet' } },
  accountant: { height: 1.68, garment: 'himation', cloth: 2, hair: 'accountant', beard: 'short', hairMat: 'greyHair', face: { age: 'old', jaw: 0.5, nose: 1.05 }, props: ['abacus'], carry: { side: 'L', grip: 'hug', prop: 'abacus' } },
  smith: { height: 1.74, garment: 'exomis', cloth: 4, hair: 'smith', beard: 'full', headgear: 'pilos', build: 1.12, apron: true, face: { age: 'adult', jaw: 0.8, nose: 1.12 }, props: ['hammer', 'tongs'] },
  sailor: { height: 1.72, garment: 'exomis', cloth: 3, hair: 'sailor', beard: 'stubble', headgear: 'pilosTilted', face: { age: 'adult', jaw: 0.6, nose: 1.0 }, props: ['rope'] },
  librarian: { height: 1.66, garment: 'himation', cloth: 0, hair: 'librarian', beard: 'long', hairMat: 'greyHair', face: { age: 'old', jaw: 0.45, nose: 1.1 }, props: ['scroll'], carry: { side: 'R', grip: 'hug', prop: 'scroll' } },
  herald: { height: 1.78, garment: 'chlamys', cloth: 2, hair: 'herald', beard: 'short', headgear: 'petasosBack', face: { age: 'adult', jaw: 0.55, nose: 1.0 }, props: ['staff'], carry: { side: 'R', grip: 'staff', prop: 'staff' } },
  painter: { height: 1.65, garment: 'chiton', cloth: 1, hair: 'painter', headgear: 'sakkos', face: { female: true, age: 'young', jaw: 0.3, nose: 0.9 }, props: ['brush', 'palette'], carry: { side: 'L', grip: 'hug', prop: 'palette' } },
  artisan: { height: 1.73, garment: 'exomis', cloth: 3, hair: 'artisan', beard: 'full', headgear: 'headband', build: 1.08, apron: true, face: { age: 'adult', jaw: 0.7, nose: 1.05 }, props: ['chisel', 'mallet'] },
  priestess: { height: 1.72, garment: 'peplos', cloth: 0, hair: 'priestess', headgear: 'veil', face: { female: true, age: 'adult', jaw: 0.3, nose: 0.95 }, props: ['phiale'] },
  // 城防与战斗角色（巡逻卫兵、城墙弓兵、劫掠者）
  guard: { height: 1.79, garment: 'exomis', cloth: 4, hair: 'guard', beard: 'short', headgear: 'helmet', cuirass: 'bronze', build: 1.1, face: { age: 'adult', jaw: 0.72, nose: 1.06 }, props: ['spear', 'shield', 'sword'], carry: { side: 'R', grip: 'staff', prop: 'spear' } },
  archer: { height: 1.75, garment: 'exomis', cloth: 3, hair: 'archer', beard: 'stubble', headgear: 'helmet', cuirass: 'leather', build: 1.02, face: { age: 'young', jaw: 0.52, nose: 1.0 }, props: ['bow', 'arrow', 'sword'] },
  raider: { height: 1.76, garment: 'exomis', cloth: 4, hair: 'raider', beard: 'full', headgear: 'hood', build: 1.08, face: { age: 'adult', jaw: 0.78, nose: 1.1 }, props: ['sword', 'shield'] },
});

export const CHARACTER_IDS = Object.freeze(Object.keys(CHARACTER_SPECS));

/** 做事时的样子：居民按行当；雅典娜按工具类别（game.mjs 传进来）。 */
export function workVariantFor(id, category = null) {
  if (id === 'athena') {
    return { read: 'read', memory: 'read', write: 'write', terminal: 'hammer', workshop: 'hammer', subagents: 'summon', web: 'haul' }[category] ?? 'read';
  }
  if (id === 'player') return 'read';
  return RESIDENT_ROLES[id]?.work ?? 'read';
}

/** 建一个人物（材质名换成材质）。 */
export function buildCharacter(M, id, overrides = {}) {
  const base = CHARACTER_SPECS[id];
  if (!base) throw new Error(`characters: unknown character '${id}'`);
  const spec = { id, ...base, ...overrides };
  spec.cloth = typeof spec.cloth === 'number' ? M.clothShades[spec.cloth] : M[spec.cloth];
  if (typeof spec.hairMat === 'string') spec.hairMat = M[spec.hairMat];
  if (spec.beard && !spec.beardMat && spec.hairMat) spec.beardMat = spec.hairMat;
  return buildFigure(M, spec);
}

/**
 * 建一位按种子定长相的居民（见 art/citizens.mjs 的 citizenLook）。和 buildCharacter 一样把衣色档位、
 * 发色的名字换成材质；不走资产清单（居民没有 Id，不能换成外部模型）。
 */
export function buildCitizen(M, lookSpec) {
  const spec = { ...lookSpec };
  spec.cloth = typeof spec.cloth === 'number' ? M.clothShades[spec.cloth] : M[spec.cloth];
  // 第二种颜色（外衣、腰带、头带）与发色（2026-10-16）：档位换成材质；老人的灰白、花白（hairMat 的名字）压过发色
  if (typeof spec.trim === 'number') spec.trim = M.clothShades[spec.trim];
  if (typeof spec.hairTone === 'number' && !spec.hairMat) spec.hairMat = M.hairShades[spec.hairTone];
  if (typeof spec.hairMat === 'string') spec.hairMat = M[spec.hairMat];
  if (spec.beard && !spec.beardMat && spec.hairMat) spec.beardMat = spec.hairMat;
  return buildFigure(M, spec);
}
