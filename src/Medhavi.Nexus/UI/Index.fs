module Medhavi.Nexus.UI

open Bolero
open Bolero.Html
open Bolero.Server.Html
open Microsoft.AspNetCore.Components
open Microsoft.AspNetCore.Components.Web
open Radzen.Blazor
open Medhavi.Contracts.Client
open Medhavi.Nexus.Configuration

[<Route "/{*path}">]
type Index() =
    inherit Component()

    [<Inject>]
    member val Config: HostConfig.NexusConfig = Unchecked.defaultof<HostConfig.NexusConfig> with get, set

    override this.Render() =
        let themeCss =
            match this.Config.Radzen.Theme.Trim().ToLowerInvariant() with
            | "material" -> VisualTheme.cssName VisualTheme.Material
            | "material-dark"
            | "materialdark" -> VisualTheme.cssName VisualTheme.MaterialDark
            | "standard" -> VisualTheme.cssName VisualTheme.Standard
            | "standard-dark"
            | "standarddark" -> VisualTheme.cssName VisualTheme.StandardDark
            | "default" -> VisualTheme.cssName VisualTheme.Default
            | "default-dark"
            | "defaultdark" -> VisualTheme.cssName VisualTheme.DefaultDark
            | "humanistic" -> VisualTheme.cssName VisualTheme.Humanistic
            | "humanistic-dark"
            | "humanisticdark" -> VisualTheme.cssName VisualTheme.HumanisticDark
            | "software-dark"
            | "softwaredark" -> VisualTheme.cssName VisualTheme.SoftwareDark
            | "software" -> VisualTheme.cssName VisualTheme.Software
            | other -> other
        doctypeHtml {
            html {
                attr.lang "en"

                head {
                    meta { attr.charset "utf-8" }

                    meta {
                        attr.name "viewport"
                        attr.content "width=device-width, initial-scale=1"
                    }

                    title { text "Medhavi APS" }

                    comp<RadzenTheme> { "Theme" => themeCss }

                    style {
                        rawHtml
                            """
                            .rz-dropdown-panel, .rz-autocomplete-panel, .rz-datepicker-popup, .rz-popup, .rz-overlaypanel {
                                z-index: 100005 !important;
                            }
                            .rz-grid-table tbody tr {
                                cursor: pointer;
                            }
                            .rz-group-header {
                                flex-wrap: wrap;
                                gap: 0.5rem;
                                align-items: center;
                            }
                            .rz-custom-header {
                                flex: 1 1 auto;
                                min-width: 0;
                            }
                            .rz-icon-col-picker {
                                width: 28px !important;
                                min-width: 28px !important;
                                max-width: 28px !important;
                                height: 28px !important;
                                min-height: 28px !important;
                                flex: 0 0 28px !important;
                                padding: 0 !important;
                                border: none !important;
                                background: transparent !important;
                                box-shadow: none !important;
                                display: inline-flex !important;
                                align-items: center !important;
                                justify-content: center !important;
                                border-radius: var(--rz-border-radius) !important;
                                cursor: pointer !important;
                            }
                            .rz-icon-col-picker:hover {
                                background: var(--rz-base-200) !important;
                            }
                            .rz-icon-col-picker .rz-dropdown-label {
                                flex: 0 0 auto !important;
                                font-size: 0 !important;
                                line-height: 0 !important;
                                padding: 0 !important;
                                margin: 0 !important;
                                width: auto !important;
                                display: inline-flex !important;
                                align-items: center !important;
                                justify-content: center !important;
                            }
                            .rz-icon-col-picker .rz-dropdown-label::before {
                                content: "view_column";
                                font-family: "Material Symbols";
                                font-size: 18px;
                                line-height: 1;
                                color: var(--rz-text-color);
                            }
                            .rz-icon-col-picker .rz-dropdown-trigger {
                                display: none !important;
                            }
                            """
                    }
                }

                body {
                    comp<Medhavi.Client.Application> { attr.renderMode(InteractiveServerRenderMode(prerender = false)) }

                    boleroScript
                    script { attr.src "_content/Radzen.Blazor/Radzen.Blazor.js" }

                    script {
                        rawHtml
                            """
                            window.addEventListener('keydown', function(e) {
                                if ((e.ctrlKey || e.metaKey) && (e.key === 'k' || e.key === 'K')) {
                                    e.preventDefault();
                                    var btn = document.getElementById('btn-command-palette');
                                    if (btn) { btn.click(); }
                                }
                            });
                            """
                    }
                }

            }
        }
