# Placemaker: the Paradox Mods page (draft)

What players would see on the mod's page. Nothing is published yet.

---

## Name

Placemaker

## Short description

Select an area and turn it into roads, a parking lot, a park, shops or about 30 other kinds of places. You see a
preview first, then build it in one go.

## Long description

Placemaker fills an area for you. Select some land, choose what you want there, check the preview and build it.

It only uses the game's own assets, so no asset packs are needed.

**How to use**

1. Click the Placemaker button at the top left, or press Ctrl+Shift+A.
2. Select an area: click a city block, click corners, brush it on, or click the road nodes around it.
3. Choose a type and a style. The preview updates as you go.
4. Press Build. Undo works if you don't like it.

**What's in it**

- Roads: street grids connected to the roads around them
- Parking: lots of any shape, with trees, lamps and fences
- Parks: parks, gardens, memorial parks, playgrounds, amphitheatres
- Beach: sand painted from the water's edge, quays and boardwalks
- Shops & squares: strip malls, mall districts, market squares, transit plazas
- Nature: wetlands, reserves, lookout hills, hiking trails, campgrounds
- Farms and Sports: farmsteads, animal parks, sports parks, golf, a skate spot

**City mode**

The City button in the panel plans and builds a whole city for you, on one tile, 2 x 2 tiles, a region, or the whole
14.3 km map. On the whole map the city is a grid of towns (a main town and satellite towns) joined by collector
connectors to the map's road outside connections.

- The plan shows the road skeleton, blocks and their land use, water pumps / sewage outlets / power plants on reserved
  blocks, city services (fire, police, health, schools, garbage, deathcare, parks), and parks and squares. You see the
  map preview and every number before anything is built.
- Options (V7): density (sparse / balanced / dense), city style (match the city theme, balanced, compact, garden), a
  variation seed, and switches for city services and parks.
- Building starts the sandbox (all unlocked, unlimited money, all map tiles), pauses the game and builds chunk by
  chunk with live progress, a failure list and a cancel button that keeps what is already built. The previous game
  speed comes back afterwards and the vanilla simulation grows the city.
- A help card in the panel explains the scopes, plan colours, options, building and growing.

Most types have a few styles. Settings are under Options > Placemaker.

**Early version**

Roads, parking and parks are the most finished. Shops and squares still need work. Known issues:

- City mode on steep maps can leave some connector roads or a town far from water out of the game's water / sewage
  network (the plan reports unmet utility sites honestly); a town without a shoreline cannot site a sewage outlet.
- Parks and squares in City mode use the existing recipe composer and can cause a short frame pause (~0.4 s) per
  amenity chunk.
- On very steep maps some roads show "net sag" / "net course off its plan" log warnings (the game re-fits them to the
  terrain; they still build and connect).
- The strict grid and superblock road presets build nothing yet
- Shops in plazas and market squares face the city street

If something looks wrong, please report it with a screenshot and your Placemaker.log (in the game's Logs folder).

City mode's whole-map plan and build have been checked on all 14 built-in maps (Archipelago, Barrier Island, Coast,
Corral Riches, Delta, Fjords, Highlands, Lakeland, Mountain Village, Plains, River Valley, San Francisco, Sunshine
Peninsula, Tampere): every map plans and builds to 100% with no failed chunks or errors.

**Credits**

Inspired by ParkingLotTool (KruemelGames), ParkManager (tomkpunkt) and Grid Road Generator. Includes Harmony by
Andreas Pardeike (MIT). Licensed GPL-3.0.

## Changelog (shown in its own panel)

1.0.0 (V7): City mode polished — density / style / seed / services / parks options, help card, complete progress page
with failure list and cancel, completion overview, frame-budgeted capture and building; checked on every built-in map.

0.1.0: first public version

---

## Pictures

- Thumbnail: `Properties/Thumbnail.png`: four shots (roads, parking, wetland, beach), the logo and name on a plain band.
- Screenshots: `Properties/Screenshots/` (8 stills from showcase v6).
