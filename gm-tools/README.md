# Mint GM Tools

Programa de Windows (Tauri 2, Astro, SolidJS y Tailwind) que instala, enciende y administra Mint en este PC.

- **Servidor:** instala el servidor en `%LOCALAPPDATA%\MintServer`, lo enciende y lo apaga, abre el juego y muestra los registros.
- **Cuentas:** muestra personajes, armas, objetos y misiones; cambia niveles, quita objetos, completa misiones atascadas y borra cuentas (con copia).
- **Dar y mejorar:** objetos, armas, personajes, nivel de cuenta y teletransportes. Si la cuenta está jugando, llega al momento.
- **Resumen:** estado de Mint, cuentas, personaje activo, progreso y accesos rápidos a las acciones más usadas.
- **Catálogo visual:** personajes y objetos con sus ilustraciones reales, búsqueda, categorías, calidad y filtros; pestañas para objetos, armas, personajes y progreso.
- **Acciones en lote:** dar todos los personajes, abrir todos los teletransportes, subir la cuenta al máximo, completar todas las misiones en curso y poner un nivel a todos los personajes.
- **Equipos y builds:** montar una build completa, organizar los equipos, repartir armas, discos y módulos, y calcular los materiales que faltan.
- **Vínculos y clasificación:** relación con cada personaje y lista propia de personajes.
- **Idiomas:** español, inglés, chino, japonés y coreano.

Usa las mismas partidas que `scripts/start-mint.ps1` (`%LOCALAPPDATA%\MintServer\data`). No se pueden usar los dos a la vez.
Las partidas se guardan en SQLite (`players-story.db`, `players-new.db` y `players.db`) dentro de la carpeta del servidor. Al primer arranque, Mint migra automáticamente los `players*.json` antiguos y los conserva como respaldo. Si vienes de una versión anterior con las partidas en `%LOCALAPPDATA%\Mint`, GM Tools las mueve a `MintServer\data` después de guardar una copia en `MintServer\backups\legacy-accounts-*`. Los respaldos de actualización del GM Tool copian los `.db`.

La marca de la aplicación sale de `src-tauri/icon-source.png` (icono incrustado en el exe) y `public/brand.webp` (interior). Los iconos de personajes, armas y objetos están en `public/game/icons/` y su mapa en `public/game/game-meta.json`; proceden del cliente 1.6.0 local, extraídos con CUE4Parse.

## Actualizaciones

Consulta la última release de `jhon1466/Mint` al abrir y cada 30 minutos. Comprueba el SHA-256, prueba el servidor nuevo, copia las cuentas
y solo entonces lo cambia. Nunca actualiza con Mint encendido. Las releases las crea `.github/workflows/release.yml` en cada subida a `main`.

## Seguridad

La API de GM (`src/Mint.GameServer/Gm/GmApi.cs`) solo escucha en 127.0.0.1 y pide una clave que se genera en cada arranque.
Sin la variable `MINT_GM_TOKEN` no se abre, así que `start-mint.ps1` funciona como siempre.

## Compilar

```powershell
powershell -ExecutionPolicy Bypass -File scripts\install-server.ps1
cd gm-tools; npm ci; npm run tauri:build
```

`install-server.ps1` compila el servidor, lo prueba y lo deja en `%LOCALAPPDATA%\MintServer\server\current`, con copia de las cuentas y sin crear ningún zip.
El zip solo lo crea GitHub Actions para las releases (`publish-server.ps1 -Zip`).

Pruebas: `cargo test` en `src-tauri`; con `MINT_TEST_ZIP` apuntando al paquete también instala, actualiza y enciende el servidor real
en una carpeta temporal. En el servidor: `Mint.GameServer gm-check`.
Si el servidor empieza a leer otra tabla, añádela a `src/Mint.GameServer/Data/server-tables.txt`.
