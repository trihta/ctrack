import "@fontsource/inter/400.css";
import "@fontsource/inter/500.css";
import "@fontsource/inter/600.css";
import "@fontsource/space-grotesk/500.css";
import "@fontsource/space-grotesk/600.css";
import "./styles.css";
import { chooseLanguage } from "./languages";

// The language first: the rest of the app reads some of its texts only once, when it is loaded.
void chooseLanguage().then(() => import("./start"));
