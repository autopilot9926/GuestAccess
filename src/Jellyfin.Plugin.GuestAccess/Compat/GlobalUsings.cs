// Where Jellyfin keeps its database entities (User, Device, PermissionKind...): they moved
// from Jellyfin.Data in 10.10 to Jellyfin.Database.Implementations in 10.11.
#if NET9_0_OR_GREATER
global using Jellyfin.Database.Implementations.Entities;
global using Jellyfin.Database.Implementations.Entities.Security;
global using Jellyfin.Database.Implementations.Enums;
#else
global using Jellyfin.Data.Entities;
global using Jellyfin.Data.Entities.Security;
global using Jellyfin.Data.Enums;
#endif
