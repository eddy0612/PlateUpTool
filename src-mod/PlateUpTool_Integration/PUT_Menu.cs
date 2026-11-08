using UnityEngine;
using Kitchen;
using Kitchen.Modules;
using KitchenLib;
using System;
using System.Runtime.Serialization;
using System.Net;

namespace PlateUpTool_Integration
{

    public class PUT_Menu<T> : KLMenu<T>
    {
        // Toggle to enable/disable the Dump Data menu action
        public PUT_Menu(Transform container, ModuleList module_list) : base(container, module_list) { }

        internal static string ErrorMessage = null;
        public static PUT_Menu<T> _this = null;

        public override void Setup(int player_id)
        {
            PlateUpTool_Integration.TDbg("Setting up menu...");
            setupMenu();
        }

        public void setupMenu() {
            _this = this;
			ModuleList.Clear();

            if (ErrorMessage == null) {
                New<SpacerElement>();
                New<SpacerElement>();
                AddButton("Open design in PlateUpTool", delegate {
                    ExportToPUT(1);
                });
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ENABLE_DEBUG")))
                {
                    AddButton("Open design in PlateUpTool (localhost)", delegate {
                        ExportToPUT(2);
                    });
                    AddButton("Open design in PlateUpTool (dev)", delegate {
                        ExportToPUT(3);
                    });
                }
                AddButton("Import design from clipboard", delegate {
                    ImportFromPUT();
                });
                New<SpacerElement>();
                AddButton("Capture diagnostic data", delegate {
                    DumpData();
                });
                // Only ever shown to a remote client: the invisible view object that carries requests to
                // the host is created by the HOST's PlateUpTool, so having no object here means the host
                // is not running the mod and these buttons cannot do anything (PUT_Net explains why when
                // they are pressed).
                if (!PUT_Net.IsLocalGame() && PUT_NetView.Active == null) {
                    AddInfo("The host also needs PlateUpTool (and KitchenLib) installed and enabled for these to work.");
                } else if (!PUT_Net.IsLocalGame() && !PUT_Net.PayloadsAreBridged()) {
                    // The host's PlateUpTool is reachable, but this machine's own serialiser does not know
                    // PlateUpTool's payload types, so nothing we send would survive the trip.
                    AddInfo("This game also needs KitchenPlatePatch installed and enabled for PlateUpTool to talk to the host.");
                }
            } else {
                New<SpacerElement>();
                New<SpacerElement>();
                AddInfo(ErrorMessage);
            }

            AddButton("Back", delegate {
                PUT_Menu<MenuAction>.ErrorMessage = null;
                RequestPreviousMenu();
            });
            ResetPanel();

            PlateUpTool_Integration.TDbg("Set up menu...");
        }

        public void showError(string message) {
            ErrorMessage = message;
            setupMenu();
            Redraw();
        }


        void ExportToPUT(int option)
        {
            PlateUpTool_Integration.TDbg("Exporting to PlateUpTool...");
            try
            {
                // Host / single player: the export runs here and the browser opens here, as always.
                // Client: the request goes to the host, which sends the finished URL back and we open it.
                PUT_Net.RequestExport(option);
                PlateUpTool_Integration.TDbg("Export requested.");
            }
            catch (Exception ex)
            {
                PlateUpTool_Integration.TError("Failed to export to PlateUpTool: " + ex.Message);
            }
        }
        void ImportFromPUT()
        {
            PlateUpTool_Integration.TDbg("Importing from clipboard into PlateUpTool...");
            try
            {
                // Host / single player: read this machine's clipboard and import here.
                // Client: read this machine's clipboard here, and only send the state string to the host.
                PUT_Net.RequestImport();
                PlateUpTool_Integration.TDbg("Import requested.");
            }
            catch (Exception ex)
            {
                PlateUpTool_Integration.TError("Failed to import into PlateUpTool: " + ex.Message);
            }
        }
        void DumpData()
        {
            PlateUpTool_Integration.TDbg("Dumping game data to log...");
            try
            {
                // Reading the room out of the ECS only works where the room actually is, i.e. on the host.
                if (!PUT_Net.IsLocalGame())
                {
                    PUT_Menu.ShowMessage("Only the host can capture diagnostic data.");
                    return;
                }
                PUT_Exporter.RequestDump();
                PlateUpTool_Integration.TDbg("DumpData completed.");
            }
            catch (Exception ex)
            {
                PlateUpTool_Integration.TError("Failed to dump data: " + ex.Message);
            }
        }
    }

    // Not the menu itself: a doorway to it.  PUT_Menu is generic (KitchenLib's KLMenu<T> needs a type
    // argument), and the code with something to say - PUT_Net reacting to a client, PUT_Exporter half
    // way through an import stage machine - should not have to know which flavour is on screen.
    internal static class PUT_Menu
    {
        /// Print into whichever PlateUpTool menu is open right now.  Null-safe because most of what gets
        /// said happens on the host in answer to a client's request, when nobody's menu is open there;
        /// in that case it goes to the log instead, and PUT_Net forwards it to the client that asked.
        internal static void ShowMessage(string message)
        {
            if (message == null) return;
            PUT_Menu<MenuAction> menu = PUT_Menu<MenuAction>._this;
            if (menu == null)
            {
                PlateUpTool_Integration.TDbg("Menu message with no menu open: " + message);
                return;
            }
            try
            {
                menu.showError(message);
            }
            catch (Exception ex)
            {
                PlateUpTool_Integration.TWarn("Could not show a menu message (" + ex.Message + "): " + message);
            }
        }
    }
}