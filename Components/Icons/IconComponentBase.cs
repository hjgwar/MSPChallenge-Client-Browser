using Microsoft.AspNetCore.Components;

namespace MSPChallenge_Client_Browser.Components.Icons;

public class IconComponentBase : ComponentBase
{
    [Parameter] public int Width { get; set; } = 13;
    [Parameter] public int Height { get; set; } = 13;
}