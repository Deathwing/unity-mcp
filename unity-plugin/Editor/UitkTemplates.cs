// UitkTemplates — starter UXML/USS pairs for manage_uitk create_uxml /
// create_uss (template: empty | menu | hud | settings_panel). Every element a
// game script would hook up has a stable #name; the USS uses the same classes,
// so create_uxml {template, createUss:true} gives a styled, working screen.

#if UNITY_EDITOR

using System.Collections.Generic;

namespace UnityMCP
{
    internal static class UitkTemplates
    {
        public static readonly string[] Names = { "empty", "menu", "hud", "settings_panel" };

        private const string Header = "<ui:UXML xmlns:ui=\"UnityEngine.UIElements\" xmlns:uie=\"UnityEditor.UIElements\" editor-extension-mode=\"False\">\n";
        private const string Footer = "</ui:UXML>\n";

        public static bool TryUxml(string name, out string content)
        {
            switch (name)
            {
                case "empty":
                    content = Header + "    <ui:VisualElement name=\"root\" style=\"flex-grow: 1;\" />\n" + Footer;
                    return true;
                case "menu":
                    content = Header +
                        "    <ui:VisualElement name=\"menu-root\" class=\"menu-root\">\n" +
                        "        <ui:VisualElement name=\"menu-panel\" class=\"menu-panel\">\n" +
                        "            <ui:Label name=\"title\" text=\"Game Title\" class=\"menu-title\" />\n" +
                        "            <ui:Button name=\"play-button\" text=\"Play\" class=\"menu-button\" />\n" +
                        "            <ui:Button name=\"settings-button\" text=\"Settings\" class=\"menu-button\" />\n" +
                        "            <ui:Button name=\"quit-button\" text=\"Quit\" class=\"menu-button\" />\n" +
                        "        </ui:VisualElement>\n" +
                        "    </ui:VisualElement>\n" + Footer;
                    return true;
                case "hud":
                    content = Header +
                        "    <ui:VisualElement name=\"hud-root\" class=\"hud-root\" picking-mode=\"Ignore\">\n" +
                        "        <ui:VisualElement name=\"top-bar\" class=\"hud-top-bar\" picking-mode=\"Ignore\">\n" +
                        "            <ui:VisualElement name=\"health-bar\" class=\"hud-bar\">\n" +
                        "                <ui:VisualElement name=\"health-fill\" class=\"hud-bar-fill\" />\n" +
                        "            </ui:VisualElement>\n" +
                        "            <ui:Label name=\"score-label\" text=\"Score: 0\" class=\"hud-label\" />\n" +
                        "        </ui:VisualElement>\n" +
                        "        <ui:VisualElement name=\"bottom-bar\" class=\"hud-bottom-bar\" picking-mode=\"Ignore\">\n" +
                        "            <ui:Label name=\"ammo-label\" text=\"30 / 90\" class=\"hud-label\" />\n" +
                        "        </ui:VisualElement>\n" +
                        "    </ui:VisualElement>\n" + Footer;
                    return true;
                case "settings_panel":
                    content = Header +
                        "    <ui:VisualElement name=\"settings-root\" class=\"settings-root\">\n" +
                        "        <ui:VisualElement name=\"settings-panel\" class=\"settings-panel\">\n" +
                        "            <ui:Label name=\"settings-title\" text=\"Settings\" class=\"settings-title\" />\n" +
                        "            <ui:Slider name=\"master-volume\" label=\"Master Volume\" low-value=\"0\" high-value=\"1\" value=\"0.8\" class=\"settings-row\" />\n" +
                        "            <ui:Slider name=\"music-volume\" label=\"Music Volume\" low-value=\"0\" high-value=\"1\" value=\"0.6\" class=\"settings-row\" />\n" +
                        "            <ui:Toggle name=\"fullscreen-toggle\" label=\"Fullscreen\" value=\"true\" class=\"settings-row\" />\n" +
                        "            <ui:DropdownField name=\"quality-dropdown\" label=\"Quality\" choices=\"Low,Medium,High\" index=\"1\" class=\"settings-row\" />\n" +
                        "            <ui:VisualElement name=\"settings-buttons\" class=\"settings-buttons\">\n" +
                        "                <ui:Button name=\"back-button\" text=\"Back\" class=\"settings-button\" />\n" +
                        "                <ui:Button name=\"apply-button\" text=\"Apply\" class=\"settings-button settings-button--primary\" />\n" +
                        "            </ui:VisualElement>\n" +
                        "        </ui:VisualElement>\n" +
                        "    </ui:VisualElement>\n" + Footer;
                    return true;
                default:
                    content = null;
                    return false;
            }
        }

        public static bool TryUss(string name, out string content)
        {
            switch (name)
            {
                case "empty":
                    content = "/* Styles for this screen. Selectors: Type, #name, .class, :hover, :active, :focus */\n";
                    return true;
                case "menu":
                    content =
                        ".menu-root {\n    flex-grow: 1;\n    align-items: center;\n    justify-content: center;\n    background-color: rgb(16, 20, 36);\n}\n\n" +
                        ".menu-panel {\n    align-items: stretch;\n    padding: 32px 40px;\n    border-radius: 12px;\n    background-color: rgba(255, 255, 255, 0.06);\n}\n\n" +
                        ".menu-title {\n    font-size: 56px;\n    -unity-font-style: bold;\n    -unity-text-align: middle-center;\n    color: rgb(240, 240, 250);\n    margin-bottom: 28px;\n}\n\n" +
                        ".menu-button {\n    width: 320px;\n    height: 60px;\n    margin: 8px 0;\n    font-size: 24px;\n    color: rgb(255, 255, 255);\n    background-color: rgb(52, 96, 180);\n    border-width: 0;\n    border-radius: 8px;\n}\n\n" +
                        ".menu-button:hover {\n    background-color: rgb(74, 122, 214);\n}\n\n" +
                        ".menu-button:active {\n    background-color: rgb(36, 70, 140);\n}\n";
                    return true;
                case "hud":
                    content =
                        ".hud-root {\n    flex-grow: 1;\n    justify-content: space-between;\n    padding: 24px;\n}\n\n" +
                        ".hud-top-bar {\n    flex-direction: row;\n    justify-content: space-between;\n    align-items: center;\n}\n\n" +
                        ".hud-bottom-bar {\n    flex-direction: row;\n    justify-content: flex-end;\n}\n\n" +
                        ".hud-bar {\n    width: 360px;\n    height: 26px;\n    padding: 3px;\n    border-radius: 6px;\n    background-color: rgba(0, 0, 0, 0.55);\n}\n\n" +
                        ".hud-bar-fill {\n    width: 75%;\n    height: 100%;\n    border-radius: 4px;\n    background-color: rgb(214, 56, 64);\n}\n\n" +
                        ".hud-label {\n    font-size: 30px;\n    -unity-font-style: bold;\n    color: rgb(255, 255, 255);\n    -unity-text-outline-width: 1px;\n    -unity-text-outline-color: rgb(0, 0, 0);\n}\n";
                    return true;
                case "settings_panel":
                    content =
                        ".settings-root {\n    flex-grow: 1;\n    align-items: center;\n    justify-content: center;\n    background-color: rgba(0, 0, 0, 0.6);\n}\n\n" +
                        ".settings-panel {\n    width: 640px;\n    padding: 32px;\n    border-radius: 12px;\n    background-color: rgb(34, 38, 52);\n}\n\n" +
                        ".settings-title {\n    font-size: 40px;\n    -unity-font-style: bold;\n    color: rgb(240, 240, 250);\n    margin-bottom: 20px;\n}\n\n" +
                        ".settings-row {\n    margin: 8px 0;\n    font-size: 20px;\n}\n\n" +
                        ".settings-row Label {\n    color: rgb(220, 224, 236);\n    min-width: 200px;\n}\n\n" +
                        ".settings-buttons {\n    flex-direction: row;\n    justify-content: flex-end;\n    margin-top: 24px;\n}\n\n" +
                        ".settings-button {\n    width: 160px;\n    height: 48px;\n    margin-left: 12px;\n    font-size: 20px;\n    border-radius: 6px;\n}\n\n" +
                        ".settings-button--primary {\n    color: rgb(255, 255, 255);\n    background-color: rgb(52, 96, 180);\n    border-width: 0;\n}\n";
                    return true;
                default:
                    content = null;
                    return false;
            }
        }
    }
}

#endif
