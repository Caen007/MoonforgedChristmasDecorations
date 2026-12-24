# Moonforged Christmas Decorations — Changelog

---

## v1.0.0 — Initial Release

---

## v1.0.1
- Corrected Small Christmas Tree dimensions.
- Temporarily removed wood-carving pieces until materials are updated.

---

## v1.0.2
- Improved performance around all Christmas decorations.
- Removed background world-check system.
- Decorations now run lighter for smoother FPS in decorated bases.
- Thanks to **Radamanto** for reporting the FPS issue from his server.
- Thanks to **HaletheBear** for testing.

---

## v1.0.3
- Added 3x new Stained Glass Windows

---

## v1.0.4
- Added Wrapping table.

## v1.0.5

* Added two elf decorations.
* Added a cake decoration.
* Added a Christmas sled.
* Added interactions and synchronization for animated lights. You can now change their blinking speed, and connected lights of the same type will synchronize with the first light.
* Added a music box containing a small skeleton.
* Added petting interactions to the reindeer. Petting one makes it sneeze and give you a Freeze Gland as a gift.
* The train can now be started, stopped, and controlled by interacting with the locomotive.
* Added a sticky-note instruction wall to the Wrapping Table explaining how to use it.
* Added two new Christmas stockings. They can store gifts created using the Wrapping Table.
* Optimized the mod files for improved performance.

## v1.0.6

* Updated the mod for Valheim 1.0 compatibility.
* Updated the Unity project to Unity 6.0.75f1 for current Valheim compatibility.
* Updated all interactive decorations for the new Valheim interaction system.
* Added support for the new Valheim build menu. All Christmas decorations are now grouped together under the **Moonforged** category.
* Added a small idle shake animation to the Wrapping Box to make it more noticeable when it is not being used.
* Added a new Wrapping Box completion animation. When a gift is finished, the box jumps slightly into the air, spins 360 degrees, and lands back on the table.
* Improved the Wrapping Table system so items are validated before wrapping materials are consumed.
* Improved Wrapping Box interaction handling and synchronization.
* Improved AssetBundle loading reliability.
* Removed old and unused wrapping and placement code.
* Cleaned and optimized the mod project for the latest Valheim and Jötunn versions. Special thanks to **James Jones** for helping figure this out.
* Updated the Moonforged Christmas Decorations icon.

## v1.0.7

* Updated internal Jötunn piece registration to avoid unnecessary mock-reference processing.
* Improved compatibility with the current Valheim / Jötunn build menu system.
* Preserved all existing prefabs, recipes, build costs, sounds, animations, storage logic, and Christmas decoration functionality.

## v1.0.8

### New decorations

* Added the White Small Christmas Tree.
* Added the Small Cute Snowman.
* Added the Sitting Santa decoration.
* Added the Yuletide Elf Boots.
* Added the Wooden Deer Ornament.

### Garland and tree lighting

* Remade the Green Christmas Garland and White Christmas Garland with new models and 26 animated bulbs each.
* The two remade garlands and both small Christmas trees now stay lit while smoothly blending through blue, red, yellow, and purple. Each color transition takes 0.9 seconds.
* Brightened the Town Square Christmas Tree and added smooth transitions to its red, yellow, and blue chase.
* Increased bulb emission on the green and white spiral garlands .

## v1.0.9

### Reindeer petting

- Petting Santa's Reindeer or Rudolph now shows pink hearts above the reindeer, plays Valheim's deer call, and displays "The reindeer is happy!" Petting no longer gives Freeze Glands.

### Building costs

- **Santa's Reindeer (Workbench):** 4 Deer Meat, 20 Deer Hide, 5 Deer Trophies, and 2 Silver.
- **Rudolph (Workbench):** 4 Deer Meat, 20 Deer Hide, 5 Deer Trophies, 1 Raspberry, and 2 Silver.
- **Santa's Sled (Forge):** 40 Wood, 20 Bronze Nails, 5 Bronze, 15 Iron, and 5 Silver.
- **Standing Santa:** Added 1 Silver to the existing recipe.
- **Sitting Santa:** Added 2 Silver to the existing recipe.
- Silver is not returned when these pieces are dismantled.

## v1.1.0 – Christmas Funfair Update

### New decorations and rides

- Added the Christmas Carousel (merry-go-round) with rideable reindeer, animated Christmas lights, glowing lanterns, music and a start/stop button.
- Added the Christmas Ferris Wheel with eight upright passenger cabins, automatic boarding and unloading, and a moving boarding ramp.
- Both attractions require a Forge and cost 20 Fine Wood, 20 Iron, 10 Black Metal and 20 Red Jute.
- Added metal gate placement and destruction effects to both attractions.

### Ride controls and multiplayer

- Added smooth acceleration and braking to both rides.
- The carousel continues while at least one passenger is seated and slows down when the last passenger gets off.
- The Ferris wheel allows eight seconds for boarding each cabin, keeps the ramp raised during boarding and unloading, and lowers it before the scenic ride.
- The Ferris wheel completes one revolution, unloads occupied cabins, and docks the next empty cabin instead of returning to Cart 1.
- Added manual start/stop controls for running either attraction while empty, with synchronized button sounds and visuals.
- Synchronized ride motion and music across players.

### Christmas lighting

- Added animated garlands and festive lighting patterns to the carousel.
- Added seven shuffled Ferris wheel light-show patterns with synchronized effects.
- Added warm cabin lanterns and continuously animated rainbow stars.
- Adjusted ride lighting intensity for a softer glow.
