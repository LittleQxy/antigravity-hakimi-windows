[CmdletBinding()]
param([Parameter(Mandatory)][string]$Launcher)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$exe = (Get-Item -LiteralPath $Launcher).FullName

# Exercise the decision functions in the *packaged* launcher. No native window is
# opened and no accessibility provider, user preferences or account is sampled.
Add-Type -ReferencedAssemblies @('System.dll','System.Windows.Forms.dll') -TypeDefinition @'
using System;
using System.Reflection;
using System.Windows.Forms;

public static class HakimiDesktopControlChecks {
    const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
    static int checks;
    static object Run(Type type, string name, params object[] args) {
        MethodInfo method = type.GetMethod(name, Static);
        if (method == null) throw new MissingMethodException(type.FullName, name);
        return method.Invoke(null, args);
    }
    static void Expect(object wanted, object actual, string scenario) {
        if (!Object.Equals(wanted, actual))
            throw new InvalidOperationException(scenario + ": expected " + wanted + ", got " + actual);
        checks++;
    }
    static object State(Type type, string name) { return Enum.Parse(type, name); }
    static object Pick(Type model, Type type, params string[] names) {
        Array states = Array.CreateInstance(type, names.Length);
        for (int i = 0; i < names.Length; i++) states.SetValue(State(type,names[i]),i);
        return Run(model, "UniqueSelection", (object)states);
    }
    public static int Verify(string launcher) {
        checks = 0;
        Assembly app = Assembly.LoadFrom(launcher);
        Type model = app.GetType("HakimiDesktop.ModelActions", true);
        Type controls = app.GetType("HakimiDesktop.DesktopControls", true);
        Type state = model.GetNestedType("RowState", BindingFlags.NonPublic);
        Expect(0,Run(model,"EffortRank","Minimal"),"Minimal is a native effort");
        Expect(0,Run(model,"NextEffort",1,4,"effortDown"),"lower to first choice");
        Expect(-1,Run(model,"NextEffort",0,3,"effortDown"),"do not underflow");
        Expect(-1,Run(model,"NextEffort",2,3,"effortUp"),"do not overflow");
        Expect(0,Run(model,"NextEffort",2,3,"effortCycle"),"wrap on cycle only");
        Expect(1,Pick(model,state,"Unknown","On","Unknown"),"explicit positive plus unreported peers");
        Expect(-1,Pick(model,state,"Off","Unknown"),"no positive evidence");
        Expect(-1,Pick(model,state,"On","Unknown","On"),"ambiguous selected rows");
        Expect(-1,Pick(model,state,"On","Conflict"),"contradictory peer");
        Expect("On",Run(model,"WithAria",State(state,"Unknown"),"enabled=true;selected=true").ToString(),"ARIA selected");
        Expect("Conflict",Run(model,"WithAria",State(state,"On"),"checked=false").ToString(),"conflicting ARIA and pattern");
        Expect("Unknown",Run(model,"WithAria",State(state,"Unknown"),@"description=x\;selected=true").ToString(),"escaped ARIA delimiter");

        Type uiaType = model.GetMethod("AcceptModelOption",Static).GetParameters()[0].ParameterType;
        object menuItem = uiaType.GetField("MenuItem").GetValue(null);
        object button = uiaType.GetField("Button").GetValue(null);
        Expect(true,Run(model,"AcceptModelOption",menuItem,"My Local Model",true),"verified custom model");
        Expect(false,Run(model,"AcceptModelOption",menuItem,"My Local Model",false),"ambiguous menu command");
        Expect(false,Run(model,"AcceptModelOption",button,"Settings",true),"non-option button");
        Expect(false,Run(model,"AcceptModelOption",menuItem,"View Usage",true),"quota footer is not a model");
        Expect(false,Run(model,"AcceptModelOption",menuItem,"Minimal",true),"an effort is not a model");
        Expect(true,Run(controls,"IsAltGrCharacter",Keys.Control|Keys.Alt|Keys.D2),"AltGr character");
        Expect(true,Run(controls,"IsAltGrCharacter",Keys.Control|Keys.Shift|Keys.Alt|Keys.Q),"Shift+AltGr character");
        Expect(false,Run(controls,"IsAltGrCharacter",Keys.Control|Keys.Alt|Keys.F2),"function key");

        Type preferences = controls.GetNestedType("Preferences",BindingFlags.Public);
        PropertyInfo keys = preferences.GetProperty("keys"), enabled = preferences.GetProperty("shortcutsEnabled");
        object clean = Run(controls,"RestorePreferences",new object[] { null });
        Expect(false,enabled.GetValue(clean,null),"fresh install never registers hotkeys");
        foreach (Keys key in (Keys[])keys.GetValue(clean,null))
            Expect(false,Run(controls,"IsAltGrCharacter",key),"new presets preserve AltGr");
        Keys[] legacy = (Keys[])((Keys[])controls.GetField("previousDefaults",Static).GetValue(null)).Clone();
        object saved = Activator.CreateInstance(preferences);
        keys.SetValue(saved,legacy,null);
        preferences.GetProperty("chineseHints").SetValue(saved,true,null);
        object migrated = Run(controls,"RestorePreferences",saved);
        Expect(false,enabled.GetValue(migrated,null),"saved hints do not imply old shortcut consent");
        Expect(true,preferences.GetProperty("chineseHints").GetValue(migrated,null),"keep old hints preference");
        legacy[0] = Keys.Control|Keys.Shift|Keys.F9;
        object custom = Run(controls,"RestorePreferences",saved);
        var restored = (Keys[])keys.GetValue(custom,null);
        Expect(true,enabled.GetValue(custom,null),"keep an explicitly customized legacy profile enabled");
        Expect(legacy[0],restored[0],"keep existing assignment");
        Expect(Keys.None,restored[11],"new action must not take a custom combination");
        enabled.SetValue(saved,false,null);
        Expect(false,enabled.GetValue(Run(controls,"RestorePreferences",saved),null),"keep explicit opt-out");
        return checks;
    }
}
'@

$count = [HakimiDesktopControlChecks]::Verify($exe)
Write-Output "Passed $count desktop control policy checks against $exe."
