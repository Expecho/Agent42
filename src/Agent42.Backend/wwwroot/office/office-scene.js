/* Agent 42 virtual office (ADR 0183): the module entry of the 3D renderer. It only publishes the factory; scene-proxy.js calls it when
   the Office view is first shown. If this module or the vendored bundle fails to load, the factory is simply absent and the page
   stays on the List view. */
import { createRenderer } from "./scene/renderer.js";

window.OfficeScene = createRenderer;
