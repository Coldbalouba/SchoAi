// SchoAI Management - Made by AJ (Ahmed Jouini)
// https://github.com/Coldbalouba/SchoAi

using System;
using System.Windows.Forms;

namespace SchoAI;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}
