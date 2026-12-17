<p align="center"><img src="docs/images/logo.png" width="128" alt="Logo de Octus"></p>
<h1 align="center">Octus</h1>
<p align="center"><b>Háblale a tu PC con Windows. Él hace los clics.</b><br>
Control por voz en español e inglés, con el Claude Code o Codex que ya usas.</p>
<p align="center"><a href="README.md">English</a> · <a href="../../releases/latest">Descargar</a> · <a href="docs/GUIDE.md">Guía completa (en inglés)</a></p>

[![Octus dibuja un gato en bicicleta en Paint y luego le pone un sombrero morado](docs/images/demo.gif)](docs/octus-demo.mp4)

<p align="center"><sub>Dibujo real de Octus con Claude Code. En esta grabación las peticiones se escribieron, se cortaron las esperas y el primer dibujo va a 2×.</sub></p>

## Qué puedes decir

| Di | Qué pasa |
| --- | --- |
| “Abre Paint” | Lo abre directamente, sin llamar a ninguna IA. |
| “Baja un poco”, “copia esto” | Un modelo pequeño y rápido elige el comando. No gasta tu plan de Claude o Codex. |
| “Abre Paint y dibuja un gato en bicicleta” | Claude o Codex lo dibuja trazo a trazo con tu ratón. |
| “¿Dónde está el botón de imprimir?” | Lo marca en la pantalla y espera a que lo pulses tú. |
| “Caballo a f3” | Hace la jugada en el tablero de ajedrez que tienes delante. |
| “Detente” | Se detiene. También si mueves el ratón o pulsas una tecla. |

## Instalar en Windows

Necesitas Windows 10 u 11 (64 bits) y un micrófono. No hacen falta permisos de administrador.

**1. Descarga.** Baja `Octus-windows-x64.zip` desde [Releases](../../releases/latest) y extráelo. La app aún no está firmada, así que Windows puede mostrar un aviso de SmartScreen. Elige **Más información → Ejecutar de todas formas** si confías en ella, o [compílala tú](#compilar).

**2. Añade dos claves.** Abre `Octus.exe`. La primera vez te lleva a **Connections**. Ambos servicios son de pago y cobran por uso.

| Clave | Para qué sirve | Consíguela |
| --- | --- | --- |
| Soniox | Pasar la voz a texto | [console.soniox.com](https://console.soniox.com) |
| OpenRouter | Elegir rápido los comandos simples | [openrouter.ai/keys](https://openrouter.ai/keys) |

Pega cada clave en su campo y pulsa **Save**. Octus comprueba que funcione y la guarda cifrada para tu cuenta de Windows.

![Pantalla de configuración con los campos para las claves](docs/images/setup.png)

**3. Conecta Claude Code o Codex.** Solo necesitas uno. Ejecuta sus comandos en PowerShell:

| | Claude Code | Codex |
| --- | --- | --- |
| Instalar | `irm https://claude.ai/install.ps1 \| iex` | `npm install -g @openai/codex` |
| Iniciar sesión | `claude auth login` | `codex login` |
| Cuenta | Plan de Claude o API key de Anthropic | Plan de ChatGPT |

**4. Comprueba.** En **Connections**, elige tu asistente y pulsa **Check connections**. Debe aparecer “Signed in with Claude plan” o “Signed in to Codex with ChatGPT”.

**5. Habla.** Pulsa **Start listening** y di “Abre la calculadora”. Pulsa **F8** para silenciar.

### Si algo no funciona

- **No encuentra Claude Code:** Octus busca la versión del instalador oficial y la de npm. Instálalo de una de esas formas.
- **Tienes una API key de Anthropic u OpenAI configurada:** Octus la ignora para que no te cobren por sorpresa. Para usar una de Anthropic, activa **Use an Anthropic API key** en **Connections** y pégala ahí. Así no necesitas `claude auth login`.
- **Una clave está mal:** pulsa **Change key** en **Connections** y pégala otra vez.

## Cómo funciona

![Cómo llega una petición a Windows: directamente, por Jev, o por Claude Code o Codex y un control de seguridad](docs/images/how-it-works.es.png)

Cada petición va por la ruta más barata que pueda resolverla entera. El modelo grande solo se usa cuando no basta con algo más simple.

- **Lee los controles, no solo píxeles.** Octus usa el árbol de accesibilidad de Windows para encontrar botones, listas y campos por su nombre. Las imágenes son el plan B, y hacen falta para dibujar.
- **El modelo propone y la app decide.** Claude Code y Codex funcionan con sus herramientas desactivadas. Sugieren un paso, y Octus lo revisa antes de hacerlo.
- **Siempre puedes interrumpir.** Mover el ratón, pulsar una tecla o decir “detente” cancela la tarea.
- **Pequeña y nativa.** C# 9, WPF y .NET Framework 4.8, sin paquetes de terceros. La app es un solo archivo de menos de 1 MB.
- **Probada.** La compilación ejecuta 385 comprobaciones sin conexión y de interfaz.

En una prueba pequeña, la mediana entre el final de la voz y la primera acción fue de 475 ms. Fueron 10 intentos con voz generada en el Explorador de archivos, así que en el uso real variará.

## Antes de usarlo

Es un prototipo. Lo más probado es el Explorador de archivos y la ventana de práctica. Lo demás es más nuevo y puede fallar.

- **Tu voz:** mientras escucha, Soniox recibe todo el audio del micrófono, incluidas las personas cercanas.
- **Tu pantalla:** el asistente recibe el texto de la ventana activa y a veces una imagen. Puedes desactivar las imágenes.
- **Confirmaciones:** pregunta antes de enviar, comprar o borrar, pero se guía por el nombre de los botones y puede escapársele alguno. Los cambios de archivos en el Explorador empiezan desactivados.
- **Fuera de límites:** contraseñas, gestores de contraseñas, terminales y ventanas de administrador.

## Compilar

Instala Visual Studio Build Tools 2019 16.11 o posterior con Roslyn y ejecuta:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Test -UI
```

La app queda en `bin\Octus.exe`.

## Licencia

[MIT](LICENSE) © [Hector Espino](https://github.com/juniorspy). Octus es un proyecto independiente, sin relación con Octus Intelligence, Anthropic, OpenAI, Soniox ni OpenRouter.
