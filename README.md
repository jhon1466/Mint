<div align="center">

<img src="assets/logo.png" alt="Mint" width="160" />

# Mint

**Servidor privado local de NTE: Neverness To Everness con GM Tools para Windows**

[![Release](https://img.shields.io/github/v/release/jhon1466/Mint?style=for-the-badge&color=14b8a6&label=release)](https://github.com/jhon1466/Mint/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/jhon1466/Mint/total?style=for-the-badge&color=52525b)](https://github.com/jhon1466/Mint/releases)
[![Last commit](https://img.shields.io/github/last-commit/jhon1466/Mint?style=for-the-badge&color=a3a3a3)](https://github.com/jhon1466/Mint/commits)

![.NET](https://img.shields.io/badge/.NET-8.0-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)
![C#](https://img.shields.io/badge/C%23-server-239120?style=for-the-badge)
![SQLite](https://img.shields.io/badge/SQLite-local-003B57?style=for-the-badge&logo=sqlite&logoColor=white)
![Rust](https://img.shields.io/badge/Rust-Tauri-B7410E?style=for-the-badge&logo=rust&logoColor=white)
![NTE](https://img.shields.io/badge/NTE-1.6.4-14b8a6?style=for-the-badge)
![Windows](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?style=for-the-badge)

<a href="https://github.com/jhon1466/Mint/releases/latest"><img src="https://img.shields.io/badge/Descargar%20Mint%20GM%20Tools-14b8a6?style=for-the-badge&logo=github&logoColor=white" alt="Descargar Mint GM Tools" /></a>
<a href="https://discord.gg/sfPVdxpv98"><img src="https://img.shields.io/badge/%C3%9Anete%20a%20Discord-5865F2?style=for-the-badge&logo=discord&logoColor=white" alt="Discord" /></a>
<a href="https://ko-fi.com/jhon1466"><img src="https://img.shields.io/badge/Ap%C3%B3yame%20en%20Ko--fi-FF5E5B?style=for-the-badge&logo=ko-fi&logoColor=white" alt="Apóyame en Ko-fi" /></a>

**Español** · [English](README.en.md) · [中文](README.zh.md) · [日本語](README.ja.md)

</div>

> **Mint es gratuito y no comercial.** Si alguien te lo vendió, te estafaron: pide el reembolso y denuncia al vendedor. La única descarga oficial es este repositorio.

> **Solo es compatible con la edición HD del juego, no con la UHD.** En el launcher oficial, elige e instala la **HD** antes de usar Mint. Son dos descargas distintas y Mint se hace y se prueba únicamente con la HD.

---

## 💬 Comunidad

<div align="center">

<a href="https://discord.gg/sfPVdxpv98"><img src="https://img.shields.io/badge/Discord-%C3%9Anete%20a%20Discord-5865F2?style=for-the-badge&logo=discord&logoColor=white&labelColor=404EED" alt="Discord" height="40" /></a>

¿Dudas, errores o ideas? Únete al **servidor de Discord**: ahí se anuncian las novedades, se reportan fallos y se ayuda con la instalación.

</div>

---

Servidor privado de **NTE: Neverness To Everness** para jugar en solitario en tu propio PC (cliente global de Windows **1.6.4**), escrito en C# (.NET 8) con SQLite. Las partidas se guardan en tu equipo.

> Proyecto sin ánimo de lucro, hecho con fines educativos y de preservación. No está afiliado a Hotta Studio, Perfect World ni a ningún editor del juego. **No incluye el juego**: necesitas tu propio cliente instalado. Sí contiene tablas de datos e iconos extraídos del cliente, que pertenecen a sus dueños y no quedan cubiertos por la licencia de Mint. Úsalo bajo tu responsabilidad.

> **En desarrollo.** Faltan sistemas y habrá errores. Mira [Estado](#estado) antes de instalar.

---

## Qué puedes hacer

- **Jugar la historia** desde el prólogo, con sus cinemáticas, personajes prestados y cambios de mapa, además de misiones secundarias y de personajes. Hay 233 misiones con todos sus pasos programados.
- **Usar 29 personajes**, con hasta 6 equipos, despertares, armas, módulos, trajes y vínculos con regalos.
- **Explorar la ciudad**: torres y cabinas para viajar, cofres, objetos del mapa, anomalías y jefes del mundo.
- **Conducir**: compra coches y motos, llámalos en la calle, repáralos y participa en carreras.
- **Vivir en la ciudad**: compra una casa, pon muebles e invita a personajes. También hay feria, tiendas y nivel de magnate.
- **Conseguir recompensas**: sorteos, correo, logros, tareas diarias, guía y pase gratuito.
- **Ir a tu ritmo**: empieza de cero o usa GM Tools para darte personajes, objetos y niveles.

Todo se guarda en tu PC. Algunas partes aún tienen fallos: en [Estado](#estado) está lo que ya se ha visto funcionar y lo que no.

---

## Instalación recomendada: Mint GM Tools

No hace falta instalar .NET, Rust ni Node, ni compilar nada.

1. Descarga `Mint-GM-Tools.exe` de la [última release](https://github.com/jhon1466/Mint/releases/latest) y ábrelo. Pide permisos de administrador porque necesita el archivo `hosts` y el puerto 443.
2. En **Servidor**, pulsa **Buscar actualizaciones** para instalar el servidor.
3. Revisa la **carpeta del juego**, elige la **partida** y pulsa **Iniciar Mint**.
4. Pulsa **Abrir el juego** y se abrirá el launcher oficial. Elige la edición **HD**, inicia sesión con tu cuenta de siempre (por ejemplo, con Google) y entra.

| Partida | Cómo empieza |
| --- | --- |
| Historia | Desde el prólogo |
| Cuenta nueva sin prólogo | Nivel 1, sin prólogo |
| La de siempre | Todo desbloqueado |

Mint **no modifica archivos del juego**. Mientras está encendido añade unas líneas marcadas `# Mint` al archivo `hosts` de Windows y las quita al detenerlo. Para volver al servidor oficial, detén Mint y abre el juego normalmente.

---

## Launcher e inicio de sesión

**¿Por qué se abre con el launcher oficial?** Porque es el que inicia tu sesión y arranca el juego. Mint no los sustituye: solo hace que el juego entre en el servidor de tu PC. Abre Mint **antes** que el juego; si Mint está apagado, entrarás en el servidor oficial.

**¿Qué cuenta uso?** La tuya de NTE, con el método de siempre, como Google. Mint no tiene registro propio.

- **Tu contraseña no pasa por Mint**: la escribes en la página oficial. Al entrar, el juego envía a Mint tu UID y una clave de sesión temporal; Mint usa el UID para saber qué partida es tuya y no guarda la clave.
- **La partida va aparte**: lo que hagas en Mint se queda en tu PC y no cambia tu partida oficial. Si entras con otra cuenta, empiezas otra partida.
- **Hay un riesgo**: el servicio oficial ve ese inicio de sesión y el juego sigue usando su antitrampas. No se puede garantizar que no haya sanciones; si te preocupa, usa una cuenta secundaria.

---

## Qué hace GM Tools

- **Servidor**: instala, actualiza, enciende y apaga Mint, abre el juego y muestra los registros. Antes de actualizar copia las cuentas.
- **Dar y mejorar**: personajes, armas, objetos, trajes y vehículos, con buscador e iconos. Si estás jugando, llega al momento.
- **Progreso**: nivel de cuenta, nivel, ruptura y despertar de personajes, y teletransportes.
- **Equipos y builds**: monta una build completa, organiza equipos, reparte armas y módulos, y calcula los materiales que te faltan.
- **Vínculos y clasificación**: consulta la relación con cada personaje y haz tu propia lista.
- **Idiomas**: español, inglés, chino, japonés y coreano. El servidor y GM Tools se actualizan solos.
- **Cuentas**: inventario, misiones atascadas y borrado de cuentas con copia de seguridad.

---

## Requisitos

| Requisito | Detalle |
| --- | --- |
| Sistema | Windows 10 u 11 de 64 bits, con permisos de administrador |
| Juego | NTE global para PC **1.6.4**, edición **HD** (carpeta `hd`). La **UHD no es compatible** y otra versión puede no entrar |
| Cuenta | Una cuenta real de NTE. El inicio de sesión es el oficial, así que hace falta internet |
| Puertos libres | TCP 443, 18080, 30031 y 30040; UDP 30130 |

---

## Estado

Mint cambia casi a diario. Cada versión pasa 26 grupos de pruebas automáticas antes de publicarse.

### Visto en el juego

- [x] Entrada al mundo, movimiento y cambio de personaje con las teclas 1-4
- [x] Prólogo, primeros capítulos de la historia y cambios de mapa
- [x] Combate, recarga de habilidades y definitivas
- [x] Formación con varios equipos, y elegir o cambiar despertares
- [x] Sorteos y su tablero
- [x] Viajes desde el mapa a torres y cabinas
- [x] Cofres con guardianes y anomalías con premio
- [x] Jefe del mundo: la ballena, con su recompensa
- [x] Motos y coches: llamarlos y conducirlos
- [x] Feria de Pukaland: casa encantada, tiro y carrusel
- [x] Regalos a personajes, modo selfi y dron
- [x] GM Tools: dar objetos que cuentan como ganados jugando

### Programado, falta confirmarlo del todo en el juego

- [ ] Casas: muebles, confort, invitados y sus acciones; acuario
- [ ] Mejoras de personajes, armas y módulos
- [ ] Tiendas, correo, logros, diarias, guía y pase gratuito
- [ ] Carreras, taxi, pedidos, reparaciones y garaje
- [ ] Magnate, tienda propia y pesca
- [ ] Mazmorras, jefes semanales, abismo y los demás jefes del mundo
- [ ] Resto de atracciones de Pukaland y máquina de garra
- [ ] Lecciones de personajes y eventos por tiempo limitado

### Todavía no funciona

- [ ] Torre final, adivinación, robo del banco, voleibol y subastas
- [ ] Muchos minijuegos de ciudad y eventos de temporada
- [ ] Algunas habilidades propias de 10 personajes, como el disparo apuntado de Nanally
- [ ] Exponer vehículos en casa
- [ ] Algunos enemigos pueden salir invisibles y hay misiones que pueden atascarse
- [ ] Multijugador: Mint es para una sola persona
- [ ] Compras con dinero real y pase de pago: no se van a añadir

¿Encontraste un fallo? Cuéntalo en [Discord](https://discord.gg/sfPVdxpv98): muchos de los arreglos salen de lo que reportan los jugadores.

---

## Compilar a mano

Necesitas [Git](https://git-scm.com/) y el [SDK de .NET 8](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
git clone https://github.com/jhon1466/Mint.git
cd Mint
powershell -ExecutionPolicy Bypass -File scripts\start-mint.ps1
```

El script pide permisos de administrador, compila, enciende el servidor y abre el launcher del juego. Se detiene con `Ctrl+C`.

| Opción | Para qué sirve |
| --- | --- |
| `-GameRoot "D:\Juegos\Neverness To Everness"` | Indicar otra carpeta del juego |
| `-SkipPrologue` | Usar la cuenta nueva sin prólogo |
| `-OldAccount` | Usar la cuenta con todo desbloqueado |
| `-NoLaunch` | Encender Mint sin abrir el juego |

Para compilar GM Tools hacen falta además [Node.js](https://nodejs.org/) y [Rust](https://rustup.rs): mira [`gm-tools/README.md`](gm-tools/README.md). No uses GM Tools y el script a la vez.

---

## Estructura

| Carpeta | Contenido |
| --- | --- |
| `src/Mint.GameServer/` | Inicio de partida, mundo, sistemas del juego y API de GM |
| `src/Mint.SdkServer/` | Lista de servidores |
| `src/Mint.Protocol/` | Formato de los mensajes de red |
| `src/Mint.Database/` | Cuentas en SQLite |
| `gm-tools/` | Mint GM Tools (Tauri, Astro y SolidJS) |
| `tools/Mint.Launcher/` | Conexión del juego con Mint |
| `scripts/` | Arranque, instalación y empaquetado |

---

## Problemas frecuentes

- **Tengo la edición UHD**: no es compatible. Instala la HD desde el launcher oficial y ábrela desde ahí.
- **Llega al 100 % y vuelve al inicio**: comprueba que el juego es la versión 1.6.4 y que tienes la última versión de Mint. Si sigue, repórtalo con los registros.
- **«Puertos en uso»**: cierra `start-mint.ps1` u otro programa que use el 443.
- **«Ahí no está NTEGlobalLauncher.exe»**: elige la carpeta donde está ese archivo.
- **El juego oficial no conecta tras un cierre brusco**: abre GM Tools otra vez, que limpia las líneas `# Mint` del archivo `hosts`.
- **Dónde están mis partidas**: en `%LOCALAPPDATA%\MintServer\data`; las copias, en `%LOCALAPPDATA%\MintServer\backups`.

Para reportar un fallo en [Discord](https://discord.gg/sfPVdxpv98), di qué hacías y adjunta la parte del registro de ese momento. **Revísalo antes**: no publiques datos de tu cuenta ni de tu sesión.

---

## Licencia

[PolyForm Noncommercial 1.0.0](LICENSE): uso, copia y modificación libres para fines no comerciales; **no se permite venderlo** ni vender el acceso. No cubre el material del juego.
