using System;

namespace Surgeo.Runtime
{
    /// <summary>
    /// A scene component that can play a scripted procedure on its own (the full body appendectomy's ScriptedSurgeon).
    /// SurgeoPlayerAutomation starts it with -surgeo-demo-surgery, saves a screenshot at every milestone when
    /// -surgeo-step-shots is given, and quits when it has finished (with -surgeo-quit). Lives in the runtime assembly so
    /// the automation does not depend on the demo assembly.
    /// </summary>
    public interface ISurgeoScriptedRun
    {
        /// <summary>Starts (or restarts) the scripted procedure from the beginning.</summary>
        void BeginScriptedRun();
        bool ScriptedRunActive { get; }
        bool ScriptedRunFinished { get; }
        /// <summary>One line state for logs.</summary>
        string StatusLine { get; }
        /// <summary>Raised when a step of the scripted run ends (argument: a short file friendly step name).</summary>
        event Action<string> Milestone;
    }
}
