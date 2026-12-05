package com.microsoft.aspire.samples.petclinic;

import java.util.List;
import java.util.Optional;

import jakarta.persistence.LockModeType;

import org.springframework.data.jpa.repository.EntityGraph;
import org.springframework.data.jpa.repository.JpaRepository;
import org.springframework.data.jpa.repository.Lock;

public interface PetRepository extends JpaRepository<Pet, Long> {
    /** Loads the pet with its owner and locks the pet's row until the transaction ends ({@code select ... for update}). */
    @Lock(LockModeType.PESSIMISTIC_WRITE)
    @EntityGraph(attributePaths = "owner")
    Optional<Pet> findByIdAndOwnerId(Long id, Long ownerId);

    /** Every pet in ID order, with their rows locked until the transaction ends. */
    @Lock(LockModeType.PESSIMISTIC_WRITE)
    List<Pet> findLockedByOrderByIdAsc();

    boolean existsByOwnerIdAndNameIgnoreCase(Long ownerId, String name);
}
