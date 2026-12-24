using System;

namespace Imperial2030.Shared.Models;

public class ClaimSeatRequest
{
    public Guid PlayerId { get; set; }
    public string? JoinCode { get; set; }
}
